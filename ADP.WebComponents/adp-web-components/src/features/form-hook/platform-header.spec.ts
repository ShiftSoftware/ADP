import { platformHeader } from './functions';

const ANDROID = 'Mozilla/5.0 (Linux; Android 15; wv) AppleWebKit/537.36 Mobile Safari/537.36';

describe('platformHeader', () => {
  it.each([
    [ANDROID, { Platform: 'Android' }],
    ['Mozilla/5.0 (Linux; Android 10; ELS-NX9 Build/HUAWEIELS-N29; wv) AppleWebKit/537.36 Mobile Safari/537.36', { Platform: 'Huawei' }],
    ['Mozilla/5.0 (Phone; OpenHarmony 5.0) AppleWebKit/537.36 ArkWeb/4.1.6.1 Mobile', { Platform: 'Huawei' }],
    ['Mozilla/5.0 (iPhone; CPU iPhone OS 18_5 like Mac OS X) AppleWebKit/605.1.15', { Platform: 'iOS' }],
    ['Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15', { Platform: 'iOS' }],
    ['', {}],
  ])('reads %s', (userAgent, expected) => {
    expect(platformHeader({ data: {} }, true, userAgent)).toEqual(expected);
  });

  it('sends nothing in web mode', () => {
    expect(platformHeader({ data: {} }, false, ANDROID)).toEqual({});
    expect(platformHeader({ data: { isMobileForm: false } }, true, ANDROID)).toEqual({});
  });
});
