import { resolveRecaptchaEndpoint } from './functions';

describe('resolveRecaptchaEndpoint', () => {
  const web = 'https://example.invalid/web';
  const app = 'https://example.invalid/app-recaptcha';

  it('uses requestAppRecaptchaUrl for a mobile form', () => {
    expect(resolveRecaptchaEndpoint({ requestUrl: web, requestAppRecaptchaUrl: app }, true)).toBe(app);
  });

  it('falls back to requestUrl for a mobile form without it', () => {
    expect(resolveRecaptchaEndpoint({ requestUrl: web }, true)).toBe(web);
  });

  it('always uses requestUrl in browser mode', () => {
    expect(resolveRecaptchaEndpoint({ requestUrl: web, requestAppRecaptchaUrl: app }, false)).toBe(web);
  });
});
