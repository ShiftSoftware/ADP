import { FormHook } from './form-hook';
import { getSharedFormLocal, LanguageKeys, MultiLingual } from '~features/multi-lingual';
import { FormElementStructure, FormHookInterface } from './interface';
import { gistLoader } from './gist-loader';
import { fetchJson } from '~lib/fetch-json';
import { AnyObjectSchema } from 'yup';
import { Grecaptcha } from '~lib/recaptcha';
import { formatISO, parse } from 'date-fns';
import { now } from '~lib/clock';
import { adpFetch, afterFormCreated, afterFormReady, emitFormLoading, formErrorEmitter, formSubmittedEmitter, requestInfo } from '~features/host-bridge';

/**
 * `data` is optional on the structure type, and `Object.hasOwn(undefined, ...)`
 * throws. That throw landed in `formDidLoadHandler` before `formContext.form`
 * was ever assigned, so a form given a malformed structure -- or none at all --
 * never mounted `form-structure` and sat on its loader forever. The
 * "wrong form structure" panel was unreachable, because it only renders inside
 * the component that never mounted.
 *
 * A present-but-false `isMobileForm` still has to beat the prop, so this is a
 * key check rather than a truthiness check.
 */
export const resolveIsMobileForm = (structure: { data?: Record<string, any> } | undefined, fallback: boolean) =>
  // @ts-ignore -- Object.hasOwn is ES2022; tsconfig targets es2021
  Object.hasOwn(structure?.data ?? {}, 'isMobileForm') ? !!structure.data.isMobileForm : fallback;

// A mobile form whose host supplies no token submits with reCAPTCHA, to requestAppRecaptchaUrl when the structure has one.
export const resolveRecaptchaEndpoint = (data: Record<string, any> | undefined, isMobileForm: boolean): string | undefined =>
  (isMobileForm && data?.requestAppRecaptchaUrl) || data?.requestUrl;

const loadRecaptcha = (key: string, language: string) =>
  new Promise<void>((resolve, reject) => {
    const script = document.createElement('script');
    script.src = `https://www.google.com/recaptcha/api.js?render=${key}&hl=${language}`;
    script.async = true;
    script.defer = true;
    script.onload = () => grecaptcha.ready(resolve);
    script.onerror = reject;

    document.head.appendChild(script);
  });

// A mobile form without requestAppRecaptchaUrl skips the script at load, so it is loaded on its first submit.
export const ensureRecaptcha = async (key: string | undefined, language: string) => {
  if (key && typeof grecaptcha === 'undefined') await loadRecaptcha(key, language);
};

export type FormLanguageChange = {
  form: FormHook<any>;
  locale: Record<string, any>;
  localeLanguage: LanguageKeys;
  structure: Record<string, any>;
};

export const formLanguageChange = async (formContext: FormLanguageChange, newLanguage: LanguageKeys) => {
  const sharedLocales = await getSharedFormLocal(newLanguage);

  const LS = formContext.structure?.data?.localization;
  const structureLocalization = typeof LS === 'object' ? (LS?.[newLanguage] ?? LS?.en ?? {}) : {};

  formContext.locale = { ...structureLocalization, sharedFormLocales: { ...sharedLocales, ...structureLocalization?.sharedFormLocales } };

  formContext.localeLanguage = newLanguage;

  formContext.form?.rerender({ rerenderAll: true });
};

export type FormErrorHandler = {
  errorMessage: string;
  locale: Record<string, any>;
  errorCallback?: (error: any, message: string) => Promise<void | boolean>;
};

export const formErrorHandler = async (formContext: FormErrorHandler, error: any) => {
  const emitError = formErrorEmitter(formContext, error);
  const message = error?.message || error?.Message?.Body || error?.message?.body || formContext.locale?.sharedFormLocales?.errors?.wildCard || '';

  let openDefaultDialog = true;
  if (formContext?.errorCallback) openDefaultDialog = !!(await formContext.errorCallback(error, message));

  if (openDefaultDialog) formContext.errorMessage = message;
  emitError(message);
};

export type FormLoadingHandler = {
  isLoading: boolean;
  loadingChanges?: (loading: boolean) => void;
};

export const formLoadingHandler = async (formContext: FormLoadingHandler, isLoading: boolean) => {
  formContext.isLoading = isLoading;
  if (formContext.loadingChanges) formContext.loadingChanges(isLoading);
  emitFormLoading(formContext, isLoading);
};

export type FormSuccessHandler = {
  el: HTMLElement;
  isLoading: boolean;
  form: FormHook<any>;
  locale: Record<string, any>;
  disableScrollToTop?: boolean;
  loadingChanges?: (loading: boolean) => void;
  successCallback?: (data: any, message?: string) => Promise<void | boolean>;
};

export const formSuccessHandler = async (formContext: FormSuccessHandler, data: any) => {
  const emitSubmitted = formSubmittedEmitter(formContext);
  let openDefaultDialog = true;
  if (formContext.successCallback) openDefaultDialog = !!(await formContext.successCallback(data, formContext.locale['Form submitted successfully.'] || ''));

  if (openDefaultDialog) formContext.form.openDialog();

  if (!formContext.disableScrollToTop) {
    const formDom = formContext.el.shadowRoot || formContext.el;

    const targetElement = formDom instanceof ShadowRoot ? formDom.firstElementChild : formDom;

    if (targetElement) {
      const yOffset = -100;
      const y = targetElement.getBoundingClientRect().top + window.pageYOffset + yOffset;

      window.scrollTo({ top: Math.max(y, 0), behavior: 'smooth' });
    }
  }
  emitSubmitted(data);
};

export type FormDidLoadHandler<B> = {
  gistId?: string;
  form: FormHook<B>;
  structureUrl?: string;
  isMobileForm: boolean;
  language: LanguageKeys;
  localeLanguage: LanguageKeys;
  structure: Record<string, any>;
  changeLanguage: (newLanguage: LanguageKeys) => Promise<void>;
};

export const formDidLoadHandler = async <T, B>(formContext: FormDidLoadHandler<B> & FormHookInterface<B>, validator: AnyObjectSchema) => {
  if (!formContext.structure) {
    if (formContext.gistId) {
      const [newGistStructure] = await Promise.all([gistLoader(formContext.gistId), formContext.changeLanguage(formContext.language)]);
      formContext.structure = newGistStructure as FormElementStructure<T>;
    } else if (formContext.structureUrl) {
      const [newGistStructure] = await Promise.all([fetchJson<FormElementStructure<T>>(formContext.structureUrl), formContext.changeLanguage(formContext.language)]);
      formContext.structure = newGistStructure;
    }
  }
  formContext.localeLanguage = formContext.language;

  await formContext.changeLanguage(formContext.language);

  const isMobileForm = resolveIsMobileForm(formContext.structure, formContext.isMobileForm);

  if (!isMobileForm || formContext.structure?.data?.requestAppRecaptchaUrl) {
    try {
      const key = formContext.structure?.data?.recaptchaKey;
      if (key) loadRecaptcha(key, formContext.language).catch(error => console.log(error));
    } catch (error) {
      console.log(error);
    }
  }

  formContext.form = new FormHook<B>(formContext, validator);
  afterFormCreated(formContext);
};

export type FormGetFormHandler = {
  form: FormHook<any>;
};

export const formGetFormHandler = async (formContext: FormGetFormHandler) => {
  if (formContext.form) return formContext.form;
};

export type HandleFormSubmit = {
  form: FormHook<any>;
};

export const handleFormSubmit = async (formContext: HandleFormSubmit) => {
  if (formContext.form) return formContext.form.submit();
};

export type FormStructureRenderedHandler = {
  formReadyCallback?: () => void;
};

export const formStructureRenderedHandler = async (formContext: FormStructureRenderedHandler, isRendered: boolean) => {
  if (isRendered) formContext.formReadyCallback?.();
  if (isRendered) afterFormReady(formContext);
};

declare const grecaptcha: Grecaptcha;

export type OnFormSubmit<T> = {
  formValues: T;
  afterSuccess?: (payload: object, header: object) => void;
  context: FormHookInterface<T> & MultiLingual & { form: FormHook<any> };
  middleware?: (payload: object, header: object, url: string) => { header: object; payload: object; url: string };
};

const marketingQueryParams = ['utm_source', 'utm_medium', 'utm_campaign', 'utm_term', 'utm_content', 'gclid', 'fbclid'];

export const getMarketingValues = (structure?: FormHookInterface<any>['structure']): Record<string, any> => {
  if (structure?.data?.disableUTMLog) return {};
  const params = new URLSearchParams(window.location.search);

  if (typeof params.get('disable_utm_log') === 'string' && params.get('disable_utm_log') === 'true') return {};

  const marketingValues = {};
  marketingQueryParams.forEach(param => {
    if (params.get(param)) marketingValues[param] = params.get(param);
  });

  return marketingValues;
};

export const onFormSubmit = async <T>({ context, formValues, middleware, afterSuccess }: OnFormSubmit<T>) => {
  try {
    context.setIsLoading(true);

    Object.keys(formValues).forEach(key => {
      if (context[`${key}-format`]) {
        formValues[key] = context[`${key}-format`];
      }
    });

    const hasAdditionalData = !!context.structure?.data?.truncatedFields && !!Object.keys(context.structure?.data?.truncatedFields)?.length;

    const additionalData: Record<string, string> = {};

    const marketingValues = getMarketingValues(context?.structure);

    let payload: Record<string, any> = { ...formValues };

    if (context.structure?.data?.extraPayload) payload = { ...payload, ...context.structure?.data?.extraPayload };

    if (context?.extraPayload) payload = { ...payload, ...context?.extraPayload };

    if (hasAdditionalData) {
      Object.entries(context.structure?.data?.truncatedFields as Record<string, string | string[]>).forEach(([oldKey, truncateValue]) => {
        if (Array.isArray(truncateValue)) {
          let constructNewValue: string = '';

          truncateValue.forEach(key => {
            constructNewValue += payload[key.toString()] || key.toString();
          });

          payload = { ...payload, [oldKey]: constructNewValue };
        } else if (typeof truncateValue === 'string' && truncateValue) {
          if (oldKey.startsWith('parse date: ')) {
            const tempKey = oldKey.replaceAll('parse date: ', '');
            payload[tempKey] = parse(payload[tempKey], truncateValue, now(context.today));
          } else if (oldKey.startsWith('format date: ')) {
            const tempKey = oldKey.replaceAll('format date: ', '');
            const parsed = payload[tempKey];

            // A truncatedFields chain can name a field that is not in the form —
            // omitted by the host, or on a step that was never reached. parse() then
            // yields an Invalid Date and formatISO throws a RangeError, which the
            // submit path surfaces to the visitor as if the server had said it.
            if (parsed instanceof Date && !Number.isNaN(parsed.getTime())) payload[tempKey] = formatISO(parsed);
            else delete payload[tempKey];
          } else {
            additionalData[truncateValue] = payload[oldKey];
            delete payload[oldKey];
          }
        }
      });

      // Snapshotted before the loop ran, this used to send an object that was
      // always empty -- while the loop filled a copy nobody read and the
      // `delete` below dropped the original. Every renamed field was lost.
      payload.additionalData = additionalData;
    }

    let header: Record<string, any> = {
      'Content-Type': 'application/json',
      'Brand': context.structure?.data?.brandId,
      'Accept-Language': context.localeLanguage || 'en',
    };

    if (context?.extraHeader) header = { ...header, ...context?.extraHeader };

    if (context.structure?.data?.extraHeader) header = { ...header, ...context.structure?.data?.extraHeader };

    let requestEndpoint = '';
    const isMobileForm = resolveIsMobileForm(context.structure, context.isMobileForm);

    if (isMobileForm && context.getMobileToken) {
      const token = await context.getMobileToken();

      if (token.toLowerCase().startsWith('bearer')) {
        header['Authorization'] = token;
        requestEndpoint = context.structure?.data?.requestAppUrl;
      } else {
        header['verification-token'] = token;
        requestEndpoint = context.structure?.data?.requestAppCheckUrl;
      }
    } else {
      requestEndpoint = resolveRecaptchaEndpoint(context.structure?.data, isMobileForm);
      if (context.structure?.data?.recaptchaKey) {
        if (isMobileForm) await ensureRecaptcha(context.structure.data.recaptchaKey, context.localeLanguage || 'en');
        const token = await grecaptcha.execute(context.structure?.data?.recaptchaKey, { action: 'submit' });
        header['Recaptcha-Token'] = token;
      }
    }

    if (context.isDev) requestEndpoint = requestEndpoint.replaceAll('production=true', 'production=false');

    if (!requestEndpoint) {
      throw new Error('Request endpoint is not configured');
    }

    const method = context.structure?.data?.requestMethod || 'POST';

    if (['get', 'head'].includes(method.toLowerCase())) header = { ...header, ...marketingValues };
    else payload = { ...payload, ...marketingValues };

    if (middleware) {
      const middlewareRes = middleware(payload, header, requestEndpoint);
      payload = { ...middlewareRes.payload };
      header = { ...middlewareRes.header };
      requestEndpoint = middlewareRes.url;
    }

    // Deferred uploads must land before the record is created — a failure here aborts the submit.
    await Promise.all(Object.values(context.form.pendingRequests).map(req => req()));

    const response = await adpFetch(requestInfo('submit', context.el), requestEndpoint, {
      headers: header,
      method: context.structure?.data?.requestMethod || 'POST',

      ...(context.structure?.data?.requestMethod?.toLowerCase() === 'get' ? {} : { body: JSON.stringify(payload) }),
    });

    if (response.ok) {
      const result = await response.json().catch(() => ({}));

      if (afterSuccess) await afterSuccess(payload, header);

      context.setSuccessCallback(result);

      setTimeout(() => {
        context.form.reset();
        context.form.rerender({ rerenderForm: true, rerenderAll: true });
      }, 100);
    } else {
      const contentType = response.headers.get('content-type') || '';

      let errorText;
      if (contentType.includes('application/json')) {
        const parsedResponse = await response.json().catch(() => ({}));
        errorText = parsedResponse?.message?.body ?? parsedResponse?.Message?.Body ?? '';
      } else {
        errorText = await response.text().catch(() => '');
      }

      throw new Error(errorText);
    }
  } catch (error) {
    console.error(error);

    context.setErrorCallback(error);
  } finally {
    context.setIsLoading(false);
  }
};

export const functionHooks = {
  formLanguageChange,
  formErrorHandler,
  handleFormSubmit,
  formLoadingHandler,
  formSuccessHandler,
  formDidLoadHandler,
  formGetFormHandler,
  onFormSubmit,
  formStructureRenderedHandler,
};
