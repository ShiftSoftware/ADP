import { resolveAppRecaptchaUrl } from './functions';

describe('resolveAppRecaptchaUrl', () => {
  const structure = { data: { requestAppRecaptchaUrl: 'https://example.invalid/app-recaptcha' } };

  it('uses the endpoint for a mobile form without a token', () => {
    expect(resolveAppRecaptchaUrl(structure, true)).toBe('https://example.invalid/app-recaptcha');
  });

  it('keeps the token path when the host supplies a token', () => {
    expect(resolveAppRecaptchaUrl(structure, true, () => 'Bearer token')).toBeUndefined();
  });

  it('is unused outside mobile mode and without the key', () => {
    expect(resolveAppRecaptchaUrl(structure, false)).toBeUndefined();
    expect(resolveAppRecaptchaUrl({ data: {} }, true)).toBeUndefined();
  });
});
