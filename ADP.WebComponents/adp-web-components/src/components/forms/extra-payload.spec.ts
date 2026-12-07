jest.mock('./defaults/validation', () => ({ getFormValidations: () => ({}) }));
jest.mock('./defaults/mappers', () => ({ getFormMappers: () => ({}) }));
jest.mock('./vehicle-quotation/element-mapper', () => ({ vehicleQuotationElements: {} }));

import { SSCLookupForm } from './ssc-lookup';
import { VehicleQuotationForm } from './vehicle-quotation';

describe.each([
  ['vehicle quotation', VehicleQuotationForm],
  ['SSC lookup', SSCLookupForm],
])('%s extraPayload', (_, Form) => {
  it('sends the structure and element values, and the element wins', async () => {
    const fetchMock = jest.fn(async () => ({ ok: false, headers: { get: () => '' }, text: async () => '' }));
    Object.assign(globalThis, { fetch: fetchMock, grecaptcha: { execute: async () => 'token' } });
    jest.spyOn(console, 'error').mockImplementation(() => undefined);

    await Form.prototype.formSubmit.call(
      {
        structure: { data: { requestUrl: 'https://example.invalid/submit', extraPayload: { campaign: 'structure', source: 'structure' } } },
        extraPayload: { campaign: 'element' },
        form: { pendingRequests: {} },
        locale: {},
        setIsLoading: () => undefined,
        setErrorCallback: () => undefined,
      } as never,
      {} as never,
    );

    const [, request] = fetchMock.mock.calls[0] as unknown as [string, { body: string }];
    expect(JSON.parse(request.body)).toMatchObject({ campaign: 'element', source: 'structure' });
  });
});
