import { h } from '@stencil/core';
import { FormSelectFetcher, FormSelectItem } from '~features/form-hook';
import { adpFetch, optionsRequestInfo } from '~features/host-bridge';
import { VehicleImageViewer } from '../../form-elements/VehicleImageViewer';
import { CalendarDaysIcon } from '~assets/calendar-days-icon';
import { format, isBefore, isEqual } from 'date-fns';
import { decodeTimeOffset } from '~lib/decode-time-offset';
import { populateItems } from '~lib/populate-items';
import { now } from '~lib/clock';
import { bookingStrings } from '../../form-elements/shift-time-slots/time-slots';

const selectedBranch = form => {
  form.addWatcher('companyBranchId');

  const branchValue = form?.getValue('companyBranchId');

  return form.context['companyBranchIdList']?.find(item => item.value === branchValue)?.meta;
};

/**
 * Resolves the four ids the calendar endpoint needs from the branch the
 * `companyBranchId` field has selected.
 *
 * That field keeps the whole branch record in its option `meta`, so company,
 * department and brand need no extra configuration. Department resolves against
 * the branch's own list rather than being hardcoded: asking a branch for a
 * department it does not have returns an empty calendar.
 */
const resolveBranchTarget = ({ form, props, anyDepartment = true }) => {
  const branch = selectedBranch(form);

  const departments: string[] = (branch?.Departments ?? []).map(d => d.IntegrationId).filter(Boolean);
  const brands: string[] = (branch?.Brands ?? []).map(b => b.IntegrationId).filter(Boolean);

  const preference: string[] = props?.departmentPreference ?? ['showroom'];
  const preferred = preference.find(d => departments.includes(d)) ?? '';
  const departmentId = anyDepartment ? preferred || departments[0] || '' : preferred;

  return {
    hasBranch: !!branch,
    companyId: branch?.CompanyIntegrationId ?? '',
    branchId: branch?.IntegrationId ?? '',
    departmentId: props?.departmentId ?? departmentId,
    brandId: props?.brandId ?? brands[0] ?? '',
  };
};

export const getFormMappers = (extraMappers: Record<string, (prop: any) => any> = {}) => ({
  submit: ({ props }) => <form-submit key={props?.name} {...props} />,

  inputPreview: ({ props }) => <form-input-preview key={props?.name} {...props} />,

  fileUploader: ({ props }) => <form-file key={props?.name} {...props} />,

  formStepper: ({ props, language }) => <form-stepper key={props?.name} language={language} {...props} />,

  back: ({ props }) => <form-stepper-control key={props?.name} {...props} />,

  stepperSubmit: ({ props }) => <form-stepper-submit key={props?.step || props?.name} {...props} />,

  name: ({ props }) => <form-input key={props?.name} {...props} />,

  lastName: ({ props }) => <form-input key={props?.name} {...props} />,

  email: ({ props }) => <form-input key={props?.name} type="email" {...props} />,

  message: ({ props }) => <form-text-area key={props?.name} {...props} />,

  text: ({ props }) => <form-input key={props?.name} {...props} type={props?.inputType} inputProps={{ autocomplete: props?.autocomplete, ...props?.inputProps }} />,

  textarea: ({ props }) => <form-text-area key={props?.name} {...props} />,

  select: ({ language, props }) => {
    const fetcher: FormSelectFetcher = async () =>
      (Array.isArray(props?.options) ? props.options : []).map(option => ({
        value: `${option?.value ?? ''}`,
        label: option?.[language] || option?.en || `${option?.value ?? ''}`,
      }));

    return <form-select key={props?.name} {...props} fetcher={fetcher} language={language} />;
  },

  file: ({ props }) => <form-file key={props?.name} {...props} />,

  vin: ({ props }) => <form-vin-input key={props?.name} {...props} />,

  vehicleImage: ({ form }) => <VehicleImageViewer form={form} />,

  phone: ({ props, isLoading }) => <form-phone-number key={props?.name} isLoading={isLoading} {...props} />,

  vehicle: ({ language, props }) => {
    const fetcher: FormSelectFetcher = async ({ signal, context }): Promise<FormSelectItem[]> => {
      const params = new URLSearchParams(window.location.search);

      const paramValue = (params.get(props?.vehicleIdQueryParam) || '')?.toLowerCase();

      const vehicleEndpoint = props.vehicleApi as string;

      const response = await adpFetch(optionsRequestInfo(context), vehicleEndpoint, { signal, headers: { 'Accept-Language': language } });

      let options;
      let defaultIndex = -1;

      if (props?.dynamic) {
        const res = await response.json();
        options = populateItems(res, props, true) as FormSelectItem[];

        options.forEach((vehicle: FormSelectItem, idx) => {
          if (!props.defaultValue && paramValue && (vehicle?.label?.toLowerCase() === paramValue || `${vehicle.value}`?.toLowerCase() === paramValue)) defaultIndex = idx;
        });
      } else if (props?.vehiclesApiStrapiFormat) {
        const res = await response.json();

        options = res.data;

        options = options.map((vehicle, idx) => {
          if (!props.defaultValue && paramValue && (vehicle?.GradeName?.toLowerCase() === paramValue || `${vehicle.id}`?.toLowerCase() === paramValue)) defaultIndex = idx;

          return {
            label: vehicle.attributes.GradeName,
            value: props?.useNamedValue ? `${vehicle?.GradeName || vehicle?.attributes?.GradeName}` : `${vehicle.id}`,
            meta: { ...vehicle, image: vehicle?.Cover?.url || vehicle.attributes.Cover.data.attributes?.url },
          };
        }) as FormSelectItem[];
      } else {
        options = await response.json();

        options = options.map((vehicle, idx) => {
          if (!props.defaultValue && paramValue && (vehicle?.Title?.toLowerCase() === paramValue || `${vehicle.ID}`?.toLowerCase() === paramValue)) defaultIndex = idx;

          return {
            label: vehicle.Title,
            value: props?.useNamedValue ? `${vehicle.Title}` : `${vehicle.ID}`,
            meta: { ...vehicle, image: vehicle.Image },
          };
        }) as FormSelectItem[];
      }

      if (!props?.defaultValue) {
        if (defaultIndex > -1) context.defaultValue = options[defaultIndex]?.value;
        else context.defaultValue = '';
      } else context.defaultValue = props?.defaultValue;

      return options;
    };

    return <form-select key={props?.name} {...props} searchable fetcher={fetcher} language={language} />;
  },

  companyBranchId: ({ language, props }) => {
    const fetcher: FormSelectFetcher = async ({ signal, context }): Promise<FormSelectItem[]> => {
      const dealerEndpoint = props?.branchApi as string;

      const response = await adpFetch(optionsRequestInfo(context), dealerEndpoint, { signal, headers: { 'Accept-Language': language } });

      const options = (await response.json()).map(dealer => ({
        label: dealer.Name,
        value: `${dealer.ID}`,
        meta: { ...dealer },
      })) as FormSelectItem[];

      return options;
    };

    return <form-select key={props?.name} {...props} clearable searchable fetcher={fetcher} language={language} />;
  },

  vacancyId: ({ language, props }) => {
    const fetcher: FormSelectFetcher = async ({ signal, context }): Promise<FormSelectItem[]> => {
      const dealerEndpoint = props?.vacancyApi as string;

      const response = await adpFetch(optionsRequestInfo(context), dealerEndpoint, { signal, headers: { 'Accept-Language': language } });

      const options = (await response.json()).map(dealer => ({
        label: dealer.Title,
        value: `${dealer.ID}`,
        meta: { ...dealer },
      })) as FormSelectItem[];

      return options;
    };

    return <form-select key={props?.name} {...props} clearable searchable fetcher={fetcher} language={language} />;
  },

  cityId: ({ language, props }) => {
    const fetcher: FormSelectFetcher = async ({ signal, context }): Promise<FormSelectItem[]> => {
      const dealerEndpoint = props?.cityApi as string;

      const response = await adpFetch(optionsRequestInfo(context), dealerEndpoint, { signal, headers: { 'Accept-Language': language } });

      const options = (await response.json()).map(dealer => ({
        label: dealer.Name,
        value: `${dealer.ID}`,
        meta: { ...dealer },
      })) as FormSelectItem[];

      return options;
    };

    return <form-select key={props?.name} {...props} clearable searchable fetcher={fetcher} language={language} />;
  },

  date: ({ props }) => <form-picker-input type="date" {...props} icon={<CalendarDaysIcon />} />,

  /**
   * Branch-aware booking slot, day-strip variant. Unlike `time` below — which
   * builds a fixed ladder from min/max/span and is therefore identical at every
   * branch on every day — this asks the branch's own calendar what is actually
   * open.
   */
  bookingSlot: ({ form, language, props }) => {
    const { hasBranch, ...target } = resolveBranchTarget({ form, props });

    return <branch-slot-picker {...props} {...target} form={form} key={props?.name} language={language} calendarApi={props?.calendarApi} isDisabled={!hasBranch} />;
  },

  /**
   * The same booking slot, month-calendar variant: a date picker that slides to
   * that day's times. Identical data, identical submitted value — the two are
   * interchangeable, so a deployment can run whichever its audience reads
   * faster without anything downstream changing.
   */
  bookingDate: ({ form, language, props }) => {
    const { hasBranch, ...target } = resolveBranchTarget({ form, props });

    return <branch-date-picker {...props} {...target} form={form} key={props?.name} language={language} calendarApi={props?.calendarApi} isDisabled={!hasBranch} />;
  },

  /**
   * The booking calendar inside a shift-input. The branch is the `companyBranchId` field's value,
   * the branch's hash ID; department and brand resolve from the branch record as above.
   */
  bookingCalendar: ({ form, language, props }) => {
    // Only the listed departments: another department's hours would look bookable but be the wrong ones.
    const { hasBranch, departmentId: preferred, brandId } = resolveBranchTarget({ form, props, anyDepartment: false });
    const offered: string[] = (selectedBranch(form)?.Departments ?? []).map(d => d.IntegrationId);
    const listed = [...new Set<string>(props?.departmentPreference ?? ['showroom'])].filter(id => offered.includes(id));
    const departments = props?.mergeDepartments === true && !props?.departmentId ? listed : [preferred].filter(Boolean);
    const merge = departments.length > 1;
    const bookable = hasBranch && departments.length > 0;
    const branchId = bookable ? String(form.getValue('companyBranchId')) : '';
    const unavailable = hasBranch && !bookable ? props?.localization?.[language]?.branchUnavailable || bookingStrings(language).branchUnavailable : '';
    const options = [
      'calendarApi',
      'utcOffset',
      'hourCycle',
      'labelFormat',
      'dayTitleFormat',
      'today',
      'disabledDates',
      'disabledWeekdays',
      'slotCounts',
      'dayTooltips',
      'fewSlots',
      'showToday',
    ];
    // Only what the structure sets, so the calendar keeps its own defaults for the rest.
    const picker = Object.fromEntries(options.filter(key => props?.[key] !== undefined).map(key => [key, props[key]]));

    return (
      <shift-input {...props} form={form} key={props?.name} language={language} isDisabled={!bookable} hint={unavailable || props?.hint}>
        <shift-booking-calendar
          {...picker}
          branchId={branchId}
          departmentId={merge ? '' : departments[0] ?? ''}
          departmentIds={merge ? departments : undefined}
          brandId={brandId}
          slot="picker"
          key="picker"
        />
      </shift-input>
    );
  },

  time: ({ language, props }) => {
    const fetcher: FormSelectFetcher = async (): Promise<FormSelectItem[]> => {
      const options: FormSelectItem[] = [];

      if (Array.isArray(props.span) && Array.isArray(props.min) && Array.isArray(props.max) && props.format) {
        let tempDate = decodeTimeOffset({ offsets: props.min, today: props.today }) as Date;
        const maxDate = decodeTimeOffset({ offsets: props.max, today: props.today }) as Date;

        while (isBefore(tempDate, maxDate) || isEqual(tempDate, maxDate)) {
          options.push({
            value: format(tempDate, props.format),
            label: format(tempDate, props.format),
          });

          tempDate = decodeTimeOffset({ offsets: props.span, date: tempDate }) as Date;
        }
      }

      return options;
    };

    return <form-select key={props?.name} {...props} clearable fetcher={fetcher} language={language} />;
  },

  modelYear: ({ form, props }) => {
    form.addWatcher('vehicle');

    return (
      <form-input
        key={props?.name}
        inputProps={{ inputMode: 'numeric' }}
        formatter={(value: string) => value.replace(/\D/g, '').slice(0, 4)}
        {...props}
        isDisabled={!form.getValue('vehicle')}
      />
    );
  },

  year: ({ language, props }) => {
    const currentYear = now(props?.today).getUTCFullYear();
    const minYear = props?.min || currentYear - 20;
    const maxYear = props?.max || currentYear;

    const options: FormSelectItem[] = [];

    for (let year = minYear; year <= maxYear; year++) {
      options.push({
        value: `${year}`,
        label: `${year}`,
      });
    }

    const fetcher: FormSelectFetcher = async ({ language }): Promise<FormSelectItem[]> => {
      let parsedOptions: FormSelectItem[] = [...options];

      if (props?.firstOption) {
        parsedOptions = [{ label: props?.firstOption?.label?.[language] || '', value: props?.firstOption?.value?.[language] || '' }, ...parsedOptions];
      }

      if (props?.lastOption) {
        parsedOptions = [...parsedOptions, { label: props?.lastOption?.label?.[language] || '', value: props?.lastOption?.value?.[language] || '' }];
      }

      return parsedOptions;
    };

    return <form-select key={props?.name} {...props} clearable fetcher={fetcher} language={language} />;
  },

  currentVehicleBrand: ({ form, language, props, locale }) => {
    const fetcher: FormSelectFetcher = async ({ signal, context }): Promise<FormSelectItem[]> => {
      const currentVehiclesEndpoint = form.context.structure?.data.currentVehiclesApi as string;

      const response = await adpFetch(optionsRequestInfo(context), currentVehiclesEndpoint, { signal, headers: { 'Accept-Language': 'en' } });

      const options = (await response.json()).filter(vehicle => vehicle.name !== 'Other');

      return [
        ...options.map(vehicle => ({
          label: vehicle.Name,
          value: `${vehicle.ID}`,
          meta: { ...vehicle },
        })),
        {
          value: 'Other',
          label: locale.Other,
        },
      ] as FormSelectItem[];
    };

    return <form-select key={props?.name} {...props} searchable fetcher={fetcher} language={language} />;
  },

  currentVehicleModel: ({ form, language, props, locale }) => {
    form.addWatcher('currentVehicleBrand');

    const currentVehicleBrand = form?.getValue('currentVehicleBrand');

    const fetcher: FormSelectFetcher = async ({}): Promise<FormSelectItem[]> => {
      if (!currentVehicleBrand) return [];

      const selectedBrand = form.context['currentVehicleBrandList']?.find(vehicle => vehicle.value === currentVehicleBrand)?.meta;

      if (!selectedBrand) return [];

      return [
        ...selectedBrand.Models.map(model => ({ label: model.Name, value: `${model.ID}` })),
        {
          value: 'Other',
          label: locale.Other,
        },
      ] as FormSelectItem[];
    };

    return (
      <form-select
        {...props}
        searchable
        key={props?.name}
        fetcher={fetcher}
        language={language}
        resetKey={currentVehicleBrand}
        fetcherKey={currentVehicleBrand}
        isRequired={currentVehicleBrand !== 'Other'}
        isDisabled={!currentVehicleBrand || currentVehicleBrand === 'Other'}
      />
    );
  },

  ownVehicle: ({ language, props }) => {
    const fetcher: FormSelectFetcher = async ({}): Promise<FormSelectItem[]> => {
      return [
        {
          value: 'yes',
          label: props?.localization?.[language]?.yes,
        },
        {
          value: 'no',
          label: props?.localization?.[language]?.no,
        },
      ] as FormSelectItem[];
    };

    return <form-select key={props?.name} {...props} fetcher={fetcher} language={language} />;
  },

  conditionalCurrentVehicleBrand: ({ form, language, props, locale }) => {
    form.addWatcher('ownVehicle');
    const ownVehicle = form?.getValue('ownVehicle') === 'yes';

    const fetcher: FormSelectFetcher = async ({ signal, context }): Promise<FormSelectItem[]> => {
      const currentVehiclesEndpoint = props?.brandApi as string;

      const response = await adpFetch(optionsRequestInfo(context), currentVehiclesEndpoint, { signal, headers: { 'Accept-Language': 'en' } });

      const options = (await response.json()).filter(vehicle => vehicle.name !== 'Other');

      return [
        ...options.map(vehicle => ({
          label: vehicle.Name,
          value: props?.useNamedValue ? vehicle.Name : `${vehicle.ID}`,
          meta: { ...vehicle },
        })),
        {
          value: 'Other',
          label: locale.Other,
        },
      ] as FormSelectItem[];
    };

    return <form-select key={props?.name} {...props} searchable fetcher={fetcher} language={language} resetKey={ownVehicle} isRequired={ownVehicle} isDisabled={!ownVehicle} />;
  },

  conditionalCurrentVehicleModel: ({ form, language, props, locale }) => {
    form.addWatcher('ownVehicle');
    form.addWatcher('conditionalCurrentVehicleBrand');

    const ownVehicle = form?.getValue('ownVehicle') === 'yes';
    const currentVehicleBrand = form?.getValue('conditionalCurrentVehicleBrand');

    const fetcher: FormSelectFetcher = async ({}): Promise<FormSelectItem[]> => {
      if (!currentVehicleBrand) return [];

      const selectedBrand = form.context['conditionalCurrentVehicleBrandList']?.find(vehicle => vehicle.value === currentVehicleBrand)?.meta;

      if (!selectedBrand) return [];

      return [
        ...selectedBrand.Models.map(model => ({ label: model.Name, value: props?.useNamedValue ? model.Name : `${model.ID}` })),
        {
          value: 'Other',
          label: locale.Other,
        },
      ] as FormSelectItem[];
    };

    return (
      <form-select
        {...props}
        searchable
        fetcher={fetcher}
        key={props?.name}
        language={language}
        resetKey={currentVehicleBrand}
        fetcherKey={currentVehicleBrand}
        isRequired={ownVehicle && currentVehicleBrand !== 'Other'}
        isDisabled={!currentVehicleBrand || currentVehicleBrand === 'Other'}
      />
    );
  },

  ...extraMappers,
});
