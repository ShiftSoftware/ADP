import { pushAnalyticsEvent } from './functions';

const contextWith = (data: Record<string, any>) =>
  ({
    localeLanguage: 'ar',
    vehicleList: [{ value: '7', label: 'Land Cruiser' }],
    structure: { tag: 'div', data },
  }) as any;

describe('pushAnalyticsEvent', () => {
  afterEach(() => {
    delete window['dataLayer'];
    delete window['gtag'];
  });

  it('pushes the configured event with the language and the mapped field labels', () => {
    const context = contextWith({
      pushAnalyticsEventTo: 'dataLayer',
      analyticsEvent: { event: 'book_a_service', form_name: 'Book a Service' },
      analyticsFields: { vehicle_model: 'vehicle' },
    });

    pushAnalyticsEvent(context, { vehicle: '7', phone: '07700000000' });

    expect(window['dataLayer']).toEqual([{ event: 'book_a_service', form_name: 'Book a Service', form_language: 'ar', vehicle_model: 'Land Cruiser' }]);
  });

  it('runs the configured calls with form values filled in', () => {
    window['gtag'] = jest.fn();

    pushAnalyticsEvent(
      contextWith({ analyticsCalls: [{ function: 'gtag', args: ['event', 'book_test_drive', { vehicle: '{vehicle}', form_language: '{language}', phone: 'none' }] }] }),
      { vehicle: '7', phone: '07700000000' },
    );

    expect(window['gtag']).toHaveBeenCalledWith('event', 'book_test_drive', { vehicle: 'Land Cruiser', form_language: 'ar', phone: 'none' });
  });

  it('pushes nothing without a target and an event name', () => {
    pushAnalyticsEvent(contextWith({ pushAnalyticsEventTo: 'dataLayer', analyticsEvent: { form_name: 'Book a Service' } }), {});
    pushAnalyticsEvent(contextWith({ analyticsEvent: { event: 'book_a_service' } }), {});

    expect(window['dataLayer']).toBeUndefined();
  });
});
