import { forceUpdate } from '@stencil/core';
import { AnyObjectSchema, SchemaDescription, mixed } from 'yup';

import { LanguageKeys, SharedFormLocales } from '~features/multi-lingual';
import { afterFormStepUpdate, scheduleValidityIfOptedIn } from '~features/host-bridge';

import { Field, FormElement, FormHookInterface, FormStateOptions, Step, Subscribers, ValidationType, WatchCallback, Watchers } from './interface';

import { FormStructure } from '../../components/form-elements/form-structure';
import { FormFile } from '../../components/form-elements/form-file';

export class FormHook<T> {
  haltValidation: boolean = false;
  private isSubmitted = false;
  private stepFormValues: any = {};
  private watchers: Watchers = {};
  private cachedValues: Partial<T> = {};
  private subscribers: Subscribers = [];
  private schemaObject: AnyObjectSchema;
  private basicSchemaObject: AnyObjectSchema;
  private onValuesUpdate: (formValues: T) => void;
  private requiredContext: Record<string, boolean>;
  private validationType: ValidationType = 'onSubmit';
  private subscribedFields: { [key: string]: Field<any> } = {};
  formErrors: { [key: string]: string } = {};

  backButtonContexts: any[] = [];
  pendingRequests: Record<string, () => Promise<void>> = {};

  formController;
  formStructure?: FormStructure;
  openDialog: () => void = () => {};
  context: FormHookInterface<T>;

  constructor(context: FormHookInterface<T>, schemaObject: AnyObjectSchema, formStateOptions?: FormStateOptions) {
    this.context = context;
    this.schemaObject = schemaObject;
    this.basicSchemaObject = schemaObject;
    this.formController = { onSubmit: this.onSubmit, onInput: this.onInput, onFocusout: this.onFocusOut };
    if (formStateOptions?.validationType) this.validationType = formStateOptions.validationType;
    this.requiredContext = this.getRequiredContext();
  }

  subscribe = (formName: string, formElement: FormElement) => {
    this.subscribers.push({ name: formName, context: formElement });

    if (formElement?.partialValidation) {
      const baseField = (this.schemaObject?.fields?.[formName] || this.basicSchemaObject?.fields?.[formName]) as AnyObjectSchema;
      if (baseField) {
        const nextField = formElement.partialValidation(baseField);
        if (nextField) {
          this.schemaObject = this.schemaObject.shape({
            [formName]: nextField,
          });
        }
      }
    }

    if (formElement?.validate) {
      const validation = formElement.validate();

      // Only shape in a real schema. A falsy validation would set fields[name] = undefined,
      // which later crashes yup describe() during getInputState.
      if (validation) {
        this.schemaObject = this.schemaObject.shape({
          [formName]: validation,
        });
      }
    }

    if (!this.schemaObject?.fields?.[formName]) {
      const { minLength, pattern } = this.structureNode(formName);
      const isRequired = this.isMarkedRequired(formName);
      let schema = mixed();

      // The booking pickers render no named input, so their value is read from the element.
      if (isRequired) schema = schema.test('required', `${formName}-require`, value => !!(value || formElement.getValue?.()));

      if (minLength || pattern)
        schema = schema.test(`${formName}-format`, `${formName}-format`, value => {
          const text = `${value ?? ''}`.trim();
          return !text || ((!minLength || text.length >= Number(minLength)) && (!pattern || new RegExp(pattern).test(text)));
        });

      if (isRequired || minLength || pattern) this.schemaObject = this.schemaObject.shape({ [formName]: schema });
    }
  };

  private structureNode = (name: string) => ({ ...this.findNode(name, this.context.structure), ...this.context.fields?.[name] });

  // Reads the structure, not the element's isRequired prop: some mappers set that prop on fields the visitor cannot fill yet.
  private isMarkedRequired = (name: string) => !!(this.requiredContext[`${name}Required`] || this.structureNode(name).isRequired);

  private findNode = (name: string, node: any) => {
    if (node?.name === name) return node;

    return Array.isArray(node?.children) ? node.children.map(child => this.findNode(name, child)).find(Boolean) : undefined;
  };

  unsubscribe = (formName: string) => {
    const baseField = this.basicSchemaObject?.fields[formName];

    if (baseField) {
      // restore the field's original definition from the base schema
      this.schemaObject = this.schemaObject.shape({ [formName]: baseField });
    } else if (this.schemaObject?.fields?.[formName]) {
      // Field was added dynamically and isn't part of the base schema (e.g. a submit-button
      // subscriber, which is not a real field). Remove it instead of shaping in `undefined` —
      // an `undefined` entry in schema.fields crashes yup describe() on the next getInputState
      // ("Cannot read properties of undefined (reading 'describe')").
      this.schemaObject = this.schemaObject.omit([formName]) as AnyObjectSchema;
    }

    this.subscribers = this.subscribers.filter(({ name }) => name !== formName);
  };

  getStepLabels = (language: LanguageKeys = 'en', selectedStep?: number): Step => {
    if (!selectedStep) selectedStep = this.formStructure?.currentStep;

    let step: Step = {
      back: '',
      title: '',
      stepCell: '',
      stepTitle: '',
      submitButton: '',
    };

    try {
      step = this.context.structure?.steps?.[selectedStep - 1]?.[language] as Step;
    } catch (error) {}

    return step;
  };

  reset() {
    this.haltValidation = true;

    this.updateStep(1, true);
    this.stepFormValues = {};
    this.subscribers.forEach(subscriber => {
      if (subscriber.context?.reset) subscriber.context?.reset();
    });
    this.pendingRequests = {};

    this.isSubmitted = false;

    this.signal({ isError: false, disabled: false });

    setTimeout(() => {
      this.haltValidation = false;
      setTimeout(() => {
        this.rerender({ rerenderForm: true, rerenderAll: true });
      }, 50);
    }, 50);
  }

  addWatcher = (key?: string, callback?: WatchCallback) => {
    if (this.watchers[key]) return;

    if (!key?.trim())
      this.watchers['all'] = ({ form }) => {
        form.rerender({ rerenderForm: true });
      };
    else if (callback) this.watchers[key] = callback;
    else
      this.watchers[key] = ({ form }) => {
        form.rerender({ rerenderForm: true });
      };
  };

  removeWatcher = (key: string) => {
    delete this.watchers[key];
  };

  onInput = (event: Event) => {
    const target = event.target as HTMLInputElement;
    let value: string | boolean = target.value;

    if (target.type === 'checkbox') value = target.checked;

    const values = { ...this.getValues(), [target.name]: value } as T;

    if (this.onValuesUpdate) this.onValuesUpdate(values);

    this.validateForm(target.name, value);
  };

  // With data.validateOnBlur a field is checked when the visitor leaves it, and from then on as they type.
  onFocusOut = (event: FocusEvent) => {
    if (!this.context.structure?.data?.validateOnBlur || this.haltValidation) return;

    type FieldElement = { el?: HTMLElement; isOpen?: boolean };
    const field = this.subscribers.find(({ context }) => (context as FieldElement)?.el?.contains(event.target as Node));
    const element = field?.context as FieldElement;

    // An open list or a move inside the same field (country code to number) is not leaving it.
    if (!element || element.isOpen || element.el.contains(event.relatedTarget as Node)) return;

    this.validateInput(field.name);
  };

  resetFormErrorMessage = () => (this.context.errorMessage = '');

  getFormErrors = () => this.formErrors;

  getFormLocale = (): [{ sharedFormLocales: SharedFormLocales }, LanguageKeys] => [this.context.locale, this.context.language];

  setCachedValues = (newValues: Partial<T>) => {
    this.cachedValues = newValues;
  };

  getValue = <T>(name: keyof T) => {
    return this.getValues<T>()[name];
  };

  // What the field shows, for a field that formats its value (a picked slot shows its label, not its ISO value).
  getDisplayValue = <T>(name: keyof T) => {
    const field = this.subscribers.find(sub => sub.name === name)?.context;
    return field?.getDisplayValue?.() || this.getValue<T>(name);
  };

  getValues = <T>(): T => {
    const formDom = this.context.el.shadowRoot || this.context.el;

    const form = formDom.querySelector('form') as HTMLFormElement;

    if (!form) return {} as T;

    const formData = new FormData(form);

    const formObject = Object.fromEntries(formData.entries());

    const elements = form.querySelectorAll('[name]') as NodeListOf<HTMLInputElement | HTMLSelectElement | HTMLTextAreaElement>;

    elements.forEach(el => {
      const elementContext = this.subscribers.find(sub => sub.name === el.name)?.context;

      if (elementContext && elementContext?.getValue) {
        formObject[el.name] = elementContext.getValue();
        return;
      }

      if (el.disabled) {
        formObject[el.name] = el.value;
        return;
      }

      if (el.type === 'file') {
        // @ts-ignore
        const files: any[] = Array.from(el?.files || []);
        const signs = (this.subscribers.find(sub => sub.name === el?.name)?.context as FormFile)?.sasFiles;

        const parsed = files.map((file, idx) =>
          signs?.[idx]
            ? {
                name: file.name,
                size: file.size,
                type: file.type,
                lastModified: file.lastModified,
                ...signs[idx],
              }
            : file,
        );

        // @ts-ignore
        formObject[el.name] = parsed;
      }
    });

    // const formObject = Object.fromEntries(formData.entries() as Iterable<[string, FormDataEntryValue]>);

    return { ...this.cachedValues, ...formObject } as T;
  };

  private focusFirstInput = (errorFields: Partial<Field<any>>[]) => {
    if (errorFields.length) {
      const formDom = this.context.el.shadowRoot || this.context.el;

      const domElements = errorFields.map(field => formDom.querySelector(`*[name="${field.name}"]`)).filter(dom => dom) as HTMLInputElement[];

      const sortedDomElements = domElements.sort((a, b) => {
        if (a.compareDocumentPosition(b) & Node.DOCUMENT_POSITION_FOLLOWING) return -1; // a comes before b

        if (a.compareDocumentPosition(b) & Node.DOCUMENT_POSITION_PRECEDING) return 1; // b comes before a

        return 0; // They are the same
      });

      if (sortedDomElements[0]) {
        if (sortedDomElements[0].hidden) {
          sortedDomElements[0].parentElement?.scrollIntoView({ behavior: 'smooth', block: 'center' });
        } else sortedDomElements[0].focus();
      }
    }
  };

  hasItemInStructure = (target, structure = this.context.structure) => {
    if (!structure) return true;

    if (typeof structure === 'string') {
      return structure === target;
    }

    const { tag, name, children, isHidden, step } = structure;

    if (!!step && step != this.formStructure?.currentStep) return false;

    if ((tag === target || name === target) && !isHidden) return true;

    if (Array.isArray(children)) {
      return children.some(child => this.hasItemInStructure(target, child));
    }

    return false;
  };

  updateStep = (newStep: number, replace = false) => {
    let tempStep = this.formStructure.currentStep;

    if (replace) tempStep = newStep;
    else tempStep += newStep;

    if (tempStep < 1) tempStep = 1;
    if (tempStep > this.context?.structure?.steps?.length) newStep = this.context?.structure?.steps?.length;

    this.formStructure.currentStep = tempStep;

    this.backButtonContexts.forEach(backButton => forceUpdate(backButton));
    this.rerender({ rerenderAll: true });
    afterFormStepUpdate(this);
  };

  private submitForm = async () => {
    // Set while a submit is already running and while a file field is uploading. Either way the
    // form must not be sent yet, and a second click would submit alongside the first.
    if (this.context.isLoading) return;

    try {
      this.isSubmitted = true;
      this.context.isLoading = true;
      this.signal({ isError: false, disabled: true });
      const formObject = { ...this.cachedValues, ...this.getValues<T>() };

      const description = this.schemaObject.describe();

      Object.entries(description.fields)
        .filter(([_, desc]) => desc.type === 'boolean')
        .forEach(([name]) => {
          // @ts-ignore
          formObject[name] = typeof formObject[name] === 'string' && formObject[name] === 'true';
        });

      const excludedFields = Object.keys(this.schemaObject.fields).filter(key => !this.hasItemInStructure(key));

      const values = await (this.schemaObject.omit(excludedFields) as AnyObjectSchema).validate(formObject, { abortEarly: false, context: this.requiredContext });

      if (this.context?.structure?.steps) {
        this.stepFormValues = { ...this?.stepFormValues, ...values };

        if (this.context?.structure?.steps?.length === this.formStructure?.currentStep) await this.context.formSubmit(this.stepFormValues);
        else this.updateStep(1);
      } else await this.context.formSubmit(values);
    } catch (error) {
      if (error.name === 'ValidationError') {
        this.formErrors = {};
        const errorFields: Partial<Field<any>>[] = [];

        error.inner.forEach((element: { path: string; message: string }) => {
          if (element.path) {
            this.formErrors[element.path] = element.message;
            if (!errorFields.find(field => field.name === element.path)) {
              errorFields.push({
                isError: true,
                name: element.path,
                errorMessage: element.message,
              });
            }
          }
        });

        console.log(this.formErrors);
        this.signal(errorFields);
        this.focusFirstInput(errorFields);
        this.rerender({ rerenderAll: true, rerenderForm: true });
      } else console.error('Unexpected Error:', error);
    } finally {
      this.signal({ disabled: false });
      this.context.isLoading = false;
    }
  };

  onSubmit = (formEvent: SubmitEvent) => {
    formEvent.preventDefault();
    this.submitForm();
  };

  /**
   * Manually trigger form submission programmatically.
   * Works the same as clicking the submit button or pressing Enter.
   */
  submit = () => {
    this.submitForm();
  };

  getRequiredContext = (): Record<string, boolean> => {
    const tempObject = {};
    try {
      if (this.context.structure?.requiredContext) {
        Object.entries(this.context.structure?.requiredContext).forEach(([key, value]) => {
          tempObject[`${key}Required`] = value;
        });
        return tempObject;
      }

      return tempObject;
    } catch (error) {
      return tempObject;
    }
  };

  getInputState = <MetaType>(name: string): Field<MetaType> => {
    const resolvedSchema = this.schemaObject.resolve({
      context: this.requiredContext,
    });

    const validationDescription = resolvedSchema.describe().fields[name] as SchemaDescription;

    let isRequired = !!validationDescription?.tests?.some(test => test.name === 'required');

    if (validationDescription) {
      try {
        resolvedSchema.validateSyncAt(name, { [name]: undefined }, { context: this.requiredContext });
      } catch (error) {
        isRequired = true;
      }
    }

    if (!this.subscribedFields[name])
      this.subscribedFields[name] = {
        name,
        isRequired,
        isError: false,
        disabled: false,
        errorMessage: '',
        continuousValidation: false,
        meta: validationDescription?.meta as MetaType,
      };

    return this.subscribedFields[name];
  };

  signal = (partialSignal: Partial<Field<any>> | Partial<Field<any>>[]) => {
    if (Array.isArray(partialSignal)) {
      partialSignal.forEach(field => {
        if (this.subscribedFields[field.name]) Object.assign(this.subscribedFields[field.name], field);
      });
    } else {
      Object.values(this.subscribedFields).forEach(field => Object.assign(field, partialSignal));
    }
  };

  validateInput = (name: string) => {
    const value = (this.getValues()[name] || '') as string;

    return this.validateForm(name, value, false);
  };

  rerender = ({ inputName, rerenderAll, rerenderForm }: { inputName?: string; rerenderForm?: boolean; rerenderAll?: boolean }) => {
    if (rerenderForm) {
      forceUpdate(this.context);

      if (this?.formStructure) forceUpdate(this?.formStructure);
    }

    if (rerenderAll) {
      this.subscribers.forEach(sub => forceUpdate(sub.context));
    } else if (inputName) {
      const ctx = this.subscribers.find(sub => sub.name === inputName)?.context;
      forceUpdate(ctx);
    }
  };

  validateForm = (name: string, value: string | boolean, strict = true) => {
    setTimeout(() => {
      const values = { ...this.getValues<T>(), [name]: value };
      const watch = this.watchers[name];
      if (watch) watch({ form: this, values });

      if (this.watchers['all']) this.watchers['all']({ form: this, values });
      scheduleValidityIfOptedIn(this);
    }, 50);

    if (strict) {
      if (this.haltValidation) return;
      if (!this.isSubmitted && this.validationType !== 'always' && !this.subscribedFields[name]?.continuousValidation) return;
    }

    const wasError = this.subscribedFields[name]?.isError;

    try {
      // @ts-ignore
      this.schemaObject.fields[name]?.validateSync(value, { context: this.requiredContext });
      this.signal([{ name, isError: false }]);
      if (wasError !== false) this.rerender({ inputName: name || '', rerenderForm: true });
      return { isError: false, errorMessage: '' };
    } catch (error) {
      if (error.message) {
        this.signal([{ name, isError: true, errorMessage: error.message }]);
        this.rerender({ inputName: name || '', rerenderForm: true });
        return { isError: true, errorMessage: error.message };
      }
    } finally {
      try {
        this.subscribedFields[name].continuousValidation = true;
      } catch (error) {}
    }
  };
}
