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

type StructureData = { data?: Record<string, any> } | undefined;

const isMobileMode = (structure: StructureData, isMobileFormProp: boolean | undefined): boolean => {
  const data = structure?.data ?? {};
  // @ts-ignore -- Object.hasOwn is ES2022; tsconfig targets es2021
  return Object.hasOwn(data, 'isMobileForm') ? !!data.isMobileForm : !!isMobileFormProp;
};

export const resolveSubmitUrl = (structure: StructureData, isMobileFormProp: boolean | undefined): string => {
  const data = structure?.data ?? {};
  return (isMobileMode(structure, isMobileFormProp) && data.requestAppUrl) || data.requestUrl;
};

export const platformHeader = (structure: StructureData, isMobileFormProp: boolean | undefined, userAgent = navigator.userAgent): { Platform?: string } => {
  if (!isMobileMode(structure, isMobileFormProp)) return {};
  // Before Android, which most Huawei phones also name.
  if (/huawei|harmony/i.test(userAgent)) return { Platform: 'Huawei' };
  if (/android/i.test(userAgent)) return { Platform: 'Android' };
  // An iPad's web view can call itself a Macintosh.
  if (/iphone|ipad|macintosh/i.test(userAgent)) return { Platform: 'iOS' };
  return {};
};

export const joinFields = (parts: string[], payload: Record<string, any>): string => {
  const values = parts.map(part => (part in payload ? (payload[part] ?? '') : part));

  return values.reduce((joined, value, index) => {
    const isUnusedSeparator = !(parts[index] in payload) && ((index > 0 && !joined) || values[index + 1] === '');
    return isUnusedSeparator ? joined : joined + value;
  }, '');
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

  try {
    const key = formContext.structure?.data?.recaptchaKey;
    if (key) {
      const script = document.createElement('script');
      script.src = `https://www.google.com/recaptcha/api.js?render=${key}&hl=${formContext.language}`;
      script.async = true;
      script.defer = true;

      document.head.appendChild(script);
    }
  } catch (error) {
    console.log(error);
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

const fieldLabel = (context: FormHookInterface<any>, formValues: Record<string, any>, field: string) => {
  const value = formValues[field];
  return context[`${field}List`]?.find(option => `${option.value}` === `${value}`)?.label ?? value;
};

const fillPlaceholders = (value: any, context: FormHookInterface<any>, formValues: Record<string, any>) => {
  if (Array.isArray(value)) return value.map(item => fillPlaceholders(item, context, formValues));
  if (value && typeof value === 'object') return Object.fromEntries(Object.entries(value).map(([key, item]) => [key, fillPlaceholders(item, context, formValues)]));
  if (typeof value !== 'string') return value;

  return value.replace(/\{(\w+)\}/g, (match, key) => {
    if (key === 'language') return context.localeLanguage || 'en';
    return key in formValues ? `${fieldLabel(context, formValues, key) ?? ''}` : match;
  });
};

export const pushAnalyticsEvent = (context: FormHookInterface<any>, formValues: Record<string, any>) => {
  const data = context.structure?.data;
  const calls: { function: string; args?: any[] }[] = [...(data?.analyticsCalls || [])];

  if (data?.pushAnalyticsEventTo && data?.analyticsEvent?.event) {
    const fields = Object.entries((data.analyticsFields || {}) as Record<string, string>).map(([key, field]) => [key, fieldLabel(context, formValues, field)]);
    const holder = data.pushAnalyticsEventTo as string;
    if (!window[holder]) (window as any)[holder] = [];
    calls.unshift({
      function: `${holder}.push`,
      args: [{ ...data.analyticsEvent, form_language: context.localeLanguage || 'en', ...Object.fromEntries(fields) }],
    });
  }

  calls.forEach(call => {
    // Tracking must never turn a saved submit into an error.
    try {
      const path = `${call.function || ''}`.split('.');
      const owner = path.slice(0, -1).reduce((target, key) => target?.[key], window as any);
      const fn = owner?.[path[path.length - 1]];
      if (typeof fn === 'function') fn.apply(owner, fillPlaceholders(call.args || [], context, formValues));
    } catch (error) {
      console.error(error);
    }
  });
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
          payload = { ...payload, [oldKey]: joinFields(truncateValue, payload) };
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
      ...platformHeader(context.structure, context.isMobileForm),
    };

    if (context?.extraHeader) header = { ...header, ...context?.extraHeader };

    if (context.structure?.data?.extraHeader) header = { ...header, ...context.structure?.data?.extraHeader };

    let requestEndpoint = resolveSubmitUrl(context.structure, context.isMobileForm);
    if (context.structure?.data?.recaptchaKey) {
      const token = await grecaptcha.execute(context.structure?.data?.recaptchaKey, { action: 'submit' });
      header['Recaptcha-Token'] = token;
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

      pushAnalyticsEvent(context, formValues);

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
