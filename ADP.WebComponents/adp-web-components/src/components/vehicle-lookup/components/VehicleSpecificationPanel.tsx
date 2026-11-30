import { FunctionalComponent, h } from '@stencil/core';
import { InferType } from 'yup';

import specificationSchema from '~locales/vehicleLookup/specification/type';
import { VehicleLookupDTO } from '~types/generated/vehicle-lookup/vehicle-lookup-dto';
import { VehicleManufacturerRecordDTO } from '~types/generated/vehicle-lookup/vehicle-manufacturer-record-dto';
import { VehicleManufacturerRecordColorDTO } from '~types/generated/vehicle-lookup/vehicle-manufacturer-record-color-dto';

import { InfoIcon } from '~assets/info-icon';
import { ArrowIcon } from '~assets/arrow-icon';

import { LookupHeadWait, PanelVerdict, StatusBadge, recordVerdict } from '~features/vehicle-info-layout';
import { ComponentLocale } from '~features/multi-lingual';

export type SpecificationLocale = InferType<typeof specificationSchema>;

/**
 * The barrier as a type: the only part of a `VehicleLookupDTO` this panel may see. Warranty,
 * campaigns, service history, sales, paint readings and accessories are other panels' questions.
 * `identifiers.brandID` is an internal hash id — never rendered, spoken, titled or logged.
 */
export type SpecificationRecord = Pick<
  VehicleLookupDTO,
  'vin' | 'isAuthorized' | 'identifiers' | 'vehicleVariantInfo' | 'vehicleSpecification' | 'vinDecode' | 'manufacturerRecord'
>;

/** What the strip — the band between the head and the body — shows. */

/** Everything the panel's strip is decided from. The pill and the accent are the family's `recordVerdict`, or `decodedVerdict`. */
export type SpecPanelState = {
  locale: SpecificationLocale;
  /** The allowed sub-objects; `undefined` before any lookup and after a clear. */
  record?: SpecificationRecord;
  /** The lookup failed: the translated message, which the pill carries in the negative tone. */
  error?: string;
};

type Props = SpecPanelState & {
  /** A lookup is in flight, or the panel is being cleared: the head leaves the band and the values go under the skeleton where they stand. */
  loading: boolean;
  /** The panel is being cleared (or failing from a settled card): the details block shuts. A lookup alone does not shut it. */
  leaving?: boolean;
  /** The pill's state and words. The accent is the owner's; the wrapper draws it. */
  verdict: Pick<PanelVerdict, 'state' | 'text'>;
  /** The locale's BCP-47 tag (`sharedLocales.lang`), for the production date's month name. */
  lang: string;
  /** The groups this vehicle has, from `detailGroups` — empty when it has no tier-2 value at all. */
  groups: DetailGroup[];
  /**
   * Kept while the block is shut, so the groups slide away rather than blink out.
   */
  retainedGroups: DetailGroup[];
  /** The reader's choice, not the vehicle's: it survives a lookup and is reset only by `clearData()`. */
  detailsOpen: boolean;
  onToggleDetails: () => void;
  /** The manufacturer's record of this VIN, from `manufacturerRecordView`; absent when the response carries none. */
  manufacturerRecord?: ManufacturerRecordView;
  /** Kept while its block is shut, as `retainedGroups` is. */
  retainedRecord?: ManufacturerRecordView;
  recordOpen: boolean;
  onToggleRecord: () => void;
};

/**
 * Trim, and treat the feed's padded `" 0 "` as empty for `numeric` fields (cylinders, doors,
 * tankCap, fuelLiter) — a placeholder, not a figure. Nothing else is rewritten: a sentinel the
 * record carries (`UNKNOWN`) is shown as sent, and the dash is reserved for an empty field.
 */
export const normalise = (raw: string | number | null | undefined, numeric = false): string => {
  if (raw === null || raw === undefined) return '';

  const text = String(raw).trim();
  if (!text) return '';
  if (!numeric) return text;

  const parsed = Number(text);
  return Number.isFinite(parsed) && parsed === 0 ? '' : text;
};

/**
 * `vehicleVariantInfo.modelYear` wins — the API states that precedence and already falls back to
 * the record's column itself. The panel adds the one case the API cannot: no variant info at all.
 * On a disagreement both show (parse as the value, column as a note): the panel cannot say which is
 * the typo, and the year decides parts and campaign eligibility.
 */
export const modelYearOf = (record?: SpecificationRecord): { year?: number; recordYear?: number } => {
  const parsed = record?.vehicleVariantInfo?.modelYear ?? undefined;
  const entry = record?.vehicleSpecification?.modelYear ?? undefined;

  if (parsed === undefined) return { year: entry };
  return parsed === entry || entry === undefined ? { year: parsed } : { year: parsed, recordYear: entry };
};

/**
 * The head's subject: the resolved description, else a code standing in for a name — still the
 * honest answer. Set in the title's typography, not the code role's, which shouts at title size.
 */
export const headValue = (record?: SpecificationRecord): string =>
  normalise(record?.vehicleSpecification?.modelDescription) ||
  normalise(record?.vehicleVariantInfo?.modelCode) ||
  normalise(record?.vehicleSpecification?.modelCode) ||
  normalise(record?.identifiers?.katashiki);

/**
 * Every value the panel would draw, normalised. `vin` and `brandID` are deliberately absent.
 */
const recordValues = (record?: SpecificationRecord): string[] => {
  const spec = record?.vehicleSpecification;
  const variant = record?.vehicleVariantInfo;
  const identifiers = record?.identifiers;
  const { year } = modelYearOf(record);

  return [
    normalise(spec?.modelDescription),
    normalise(variant?.modelCode),
    normalise(spec?.modelCode),
    normalise(identifiers?.katashiki),
    normalise(spec?.variantDescription),
    normalise(identifiers?.variant),
    year === undefined ? '' : String(year),
    normalise(spec?.productionDate),
    normalise(variant?.sfx),
    normalise(identifiers?.color),
    normalise(spec?.exteriorColor),
    normalise(identifiers?.trim),
    normalise(spec?.interiorColor),
    normalise(spec?.engine),
    normalise(spec?.engineCode),
    normalise(spec?.engineType),
    normalise(spec?.cylinders, true),
    normalise(spec?.fuel),
    normalise(spec?.tankCap, true) || normalise(spec?.fuelLiter, true),
    normalise(spec?.transmission),
    normalise(spec?.transmissionCode),
    normalise(spec?.class),
    normalise(spec?.bodyType),
    normalise(spec?.style),
    normalise(spec?.doors, true),
    normalise(spec?.side),
    normalise(spec?.lightHeavyType),
  ];
};

/**
 * Whether the distributor holds a record — **by value, not by object**. The evaluators build these
 * objects for every VIN, so an unknown one arrives as `{}`; testing the objects painted the accent
 * green over a blank card, which is a verdict read off an absence.
 */
export const hasRecords = (record?: SpecificationRecord): boolean => recordValues(record).some(Boolean);

/**
 * The manufacturer's own record of the VIN, when the response carries one. By value, like
 * `hasRecords`. It is a second source beside the distributor's and never stands in for it.
 */
export const manufacturerRecordOf = (record: SpecificationRecord | undefined, isError: boolean): VehicleManufacturerRecordDTO | undefined => {
  const manufacturer = record?.manufacturerRecord;
  if (isError || !record?.vin || !manufacturer) return undefined;

  const values = [
    manufacturer.katashiki,
    manufacturer.catalogCode,
    manufacturer.modelDescription,
    manufacturer.productionDate,
    manufacturer.engineCode,
    manufacturer.transmissionCode,
    manufacturer.exteriorColor?.code,
    manufacturer.exteriorColor?.description,
    manufacturer.interiorColor?.code,
    manufacturer.interiorColor?.description,
    manufacturer.interiorTrimCode,
    ...(manufacturer.options ?? []).flatMap(option => [option?.name, option?.value]),
  ];

  return values.some(value => normalise(value)) ? manufacturer : undefined;
};

export type DecodedValues = {
  model: string;
  katashiki: string;
  year?: number;
  /** Set when the manufacturer has a record of the VIN: the rest of the grid reads from it. */
  manufacturer?: VehicleManufacturerRecordDTO;
};

/**
 * All the panel may say about a vehicle the distributor has no record of: what the API marks as
 * read from the VIN, and what the manufacturer recorded for it. `hasRecords` never counts either.
 * The VIN's row names the model in the host's own words, so it leads there; the manufacturer's
 * katashiki is the full one, so it leads there.
 */
export const decodedValues = (record: SpecificationRecord | undefined, isError: boolean): DecodedValues | undefined => {
  if (isError || !record?.vin || record.isAuthorized !== false) return undefined;

  const manufacturer = manufacturerRecordOf(record, isError);
  const model = normalise(record.vinDecode?.modelDescription) || normalise(manufacturer?.modelDescription);
  const katashiki = normalise(manufacturer?.katashiki) || normalise(record.vinDecode?.katashiki);
  // VIN character 10. The API sends it only beside a model or a katashiki, so it never stands alone.
  const year = record.vinDecode?.modelYear ?? undefined;

  return manufacturer || model || katashiki ? { model, katashiki, year, manufacturer } : undefined;
};

/** Amber, a statement without a verdict: without it nothing says where the values came from. */
export const decodedVerdict = (locale: SpecificationLocale): PanelVerdict => ({ state: 'neutral', text: locale.decodedFromVin, accent: 'neutral' });

/** Red, and said outright: a manufacturer's record does not put the vehicle in the distributor's. */
export const manufacturerVerdict = (locale: SpecificationLocale): PanelVerdict => ({ state: 'negative', text: locale.greyImportUnauthorized, accent: 'negative' });

/** The panel's pill and accent; `error` is the translated message of a failed lookup. */
export const specificationVerdict = (record: SpecificationRecord | undefined, locale: ComponentLocale<typeof specificationSchema>, error?: string): PanelVerdict => {
  const decoded = decodedValues(record, !!error);
  if (decoded) return decoded.manufacturer ? manufacturerVerdict(locale) : decodedVerdict(locale);

  return recordVerdict({
    locale: locale.sharedLocales,
    error,
    vehicleLoaded: !!record?.vin,
    authorized: record?.isAuthorized,
    // By value, not by object: the evaluators hand back `{}` for a VIN they know nothing about,
    // and a green accent over a blank card is a verdict read off an absence.
    hasRecords: hasRecords(record),
  });
};

/**
 * One labelled value: `text`, an optional smaller `note`, or `colour` for the two code+name cells.
 */
export type SpecCell = {
  key: string;
  label: string;
  /** Every title the slot can carry, `label` among them, for the one slot whose title follows its value. */
  titles?: string[];
  /** The typographic role: a code, a figure, or a word. An empty cell takes the grey dash's. */
  role: 'code' | 'figure' | 'word';
  text: string;
  note?: string;
  /** The words beside a code: the catalogue's text for the trim, next to the vehicle's own code. */
  description?: string;
  colour?: SpecColour;
  /** Set when the value came from the manufacturer's record: the words of the cell's source mark. */
  source?: string;
};

/**
 * The code, and the name the distributor resolved for it. Nothing else: no invented colour, no
 * "unknown" label, and no depiction of the paint — a code alone knows neither model nor year.
 */
export type SpecColour = {
  code: string;
  name: string;
};

/** A tier-2 group and the cells that will actually render in it. */
export type DetailGroup = { key: 'powertrain' | 'body'; label: string; cells: SpecCell[] };

const same = (a: string, b: string) => !!a && a.trim().toUpperCase() === b.trim().toUpperCase();

/** Whether the record left this slot empty — a dash, not a blank. */
export const cellIsEmpty = (cell: SpecCell): boolean => (cell.colour ? !cell.colour.code && !cell.colour.name : !cell.text);

/**
 * Intl locales for one of the family's four languages. Must be handed `sharedLocales.lang`, never
 * `.language`: "english" / "arabic" are valid subtags Intl has no data for, so it silently resolves
 * them to the runtime default. A list, not a tag, so Intl falls back on its own — Sorani (`ckb`) is
 * patchy on older Android WebViews and Arabic is a better last resort there than English.
 */
const INTL_LOCALES: Record<string, string[]> = {
  en: ['en'],
  ar: ['ar'],
  ku: ['ckb', 'ku', 'ar'],
  ru: ['ru'],
};

export const intlLocalesFor = (lang: string): string[] => INTL_LOCALES[lang] ?? INTL_LOCALES.en;

const dateOf = (raw: string | undefined): Date | undefined => {
  const value = normalise(raw);
  const date = value ? new Date(value) : undefined;

  return date && !Number.isNaN(date.getTime()) ? date : undefined;
};

const formatDate = (raw: string | undefined, lang: string, options: Intl.DateTimeFormatOptions): string => {
  try {
    return dateOf(raw)?.toLocaleDateString(intlLocalesFor(lang), options) ?? '';
  } catch {
    return '';
  }
};

/**
 * Month and year: the record's date is a first-of-month, so printing a day would be a claim.
 */
export const productionMonth = (raw: string | undefined, lang: string): string => formatDate(raw, lang, { year: 'numeric', month: 'long' });

const colourOf = (colour: VehicleManufacturerRecordColorDTO | undefined): SpecColour => ({ code: normalise(colour?.code), name: normalise(colour?.description) });

/**
 * The words of a cell's source mark, for the fields the response says it filled from the
 * manufacturer's record (`usedFor`). Nothing for a vehicle the panel may not speak for.
 */
const sourceMarks = (record: SpecificationRecord | undefined, locale: SpecificationLocale, readable: boolean) => {
  const manufacturer = readable ? record?.manufacturerRecord : undefined;
  const used = manufacturer?.usedFor ?? [];
  const source = normalise(manufacturer?.source);
  const words = source ? `${locale.manufacturerRecord}: ${source}` : locale.manufacturerRecord;

  return (field: string): string | undefined => (used.includes(field) ? words : undefined);
};

/**
 * Tier 1 — the identity grid: the same eight titled slots in every state, only their values change.
 * `readable` false (no vehicle, an error, or no record) empties every cell but what `decoded` holds;
 * the renderer decides whether an empty cell reads as a dash ("nothing here") or a blank ("no vehicle yet").
 */
export const exteriorColour = (record: SpecificationRecord | undefined): SpecColour => ({
  code: normalise(record?.identifiers?.color),
  // The name is the host's own backend's, and nothing else's. A reference table keyed by code
  // alone cannot name a car: 543 of 701 published codes carry more than one name, because a code
  // is unique only with the model and the year it was built under.
  name: normalise(record?.vehicleSpecification?.exteriorColor),
});

export const identityCells = (record: SpecificationRecord | undefined, locale: SpecificationLocale, lang: string, readable: boolean, decoded?: DecodedValues): SpecCell[] => {
  const spec = readable ? record?.vehicleSpecification : undefined;
  const variant = readable ? record?.vehicleVariantInfo : undefined;
  const identifiers = readable ? record?.identifiers : undefined;
  const { year, recordYear } = readable ? modelYearOf(record) : {};
  const source = sourceMarks(record, locale, readable);
  // Only ever set for a VIN the distributor has no record of: a recorded vehicle's cells are its own.
  const manufacturer = decoded?.manufacturer;
  const modelYear = year ?? decoded?.year;
  // The year a vehicle was built in is not its model year, so the cell is titled for what it holds.
  const productionYear = modelYear === undefined ? dateOf(manufacturer?.productionDate)?.getFullYear() : undefined;
  const shownYear = modelYear ?? productionYear;

  // The head's label is "Model" and carries the description; this cell carries the code. Where the
  // two resolve to the same string — a catalogue with no separate code, or a vehicle whose
  // description never resolved and whose head therefore shows the code — the cell dashes rather
  // than print one string under two labels.
  const modelCode = normalise(variant?.modelCode) || normalise(spec?.modelCode);

  return [
    { key: 'modelCode', label: locale.modelCode, role: 'code', text: same(modelCode, headValue(readable ? record : undefined)) ? '' : modelCode },
    { key: 'variant', label: locale.variant, role: 'code', text: normalise(identifiers?.variant) },
    { key: 'katashiki', label: locale.katashiki, role: 'code', text: decoded?.katashiki || normalise(identifiers?.katashiki) },
    {
      key: 'modelYear',
      label: productionYear === undefined ? locale.modelYear : locale.productionYear,
      titles: [locale.modelYear, locale.productionYear],
      role: 'figure',
      // Four digits, never a locale grouping separator: a year is not a quantity.
      text: shownYear === undefined ? '' : String(shownYear),
      note: recordYear === undefined ? undefined : `${locale.recordYearNote} ${recordYear}`,
    },
    {
      key: 'productionDate',
      label: locale.productionDate,
      role: 'figure',
      text: productionMonth(spec?.productionDate ?? manufacturer?.productionDate, lang),
      source: source('productionDate'),
    },
    { key: 'sfx', label: locale.sfx, role: 'code', text: normalise(variant?.sfx) },
    // The paint code and the trim code are `identifiers`, the same object as the variant and the
    // katashiki: they *are* identity, and the paint is the first thing an advisor uses to find the
    // car in the lot. Both read as the code and whatever the distributor resolved for it.
    {
      key: 'exteriorColour',
      label: locale.exteriorColour,
      role: 'code',
      text: '',
      colour: manufacturer ? colourOf(manufacturer.exteriorColor) : exteriorColour(readable ? record : undefined),
      source: source('exteriorColor'),
    },
    {
      key: 'interiorColour',
      label: locale.interiorColour,
      role: 'code',
      text: '',
      colour: manufacturer ? colourOf(manufacturer.interiorColor) : { code: normalise(identifiers?.trim), name: normalise(spec?.interiorColor) },
      source: source('interiorColor'),
    },
  ];
};

/**
 * Engine and transmission: the vehicle's own code leads and the catalogue's text for its trim
 * describes it. They are different kinds of value, so neither replaces the other; without a code
 * the text stands alone.
 */
const codedCell = (key: string, label: string, code: string, text: string, source?: string): SpecCell =>
  code ? { key, label, role: 'code', text: code, description: same(code, text) ? '' : text, source } : { key, label, role: 'word', text, source };

/**
 * Tier 2 — the other twelve fields in two groups, empty fields and empty groups dropped. The
 * variable structure, so it lives in a `.collapsible`. The summary row reads this same result, so
 * its promise cannot drift from what opening it delivers.
 *
 * Coded values render verbatim: `side` reads `LHD` or `1`, `fuel` `Petrol` or `P`. The panel is not
 * a decoder — expanding `1` would be a guess at a coding it has never been told.
 */
export const detailGroups = (record: SpecificationRecord | undefined, locale: SpecificationLocale, readable: boolean, decoded?: DecodedValues): DetailGroup[] => {
  const spec = readable ? record?.vehicleSpecification : undefined;
  const source = sourceMarks(record, locale, readable);
  // As in the identity grid: the record's own codes, only for a VIN the distributor has no record of.
  const manufacturer = decoded?.manufacturer;

  const bodyType = normalise(spec?.bodyType);
  const style = normalise(spec?.style);
  // One cell for two fields: both are litres, and `fuelLiter` is not populated by the evaluator
  // today — the fallback is there for a host that fills it.
  const capacity = normalise(spec?.tankCap, true) || normalise(spec?.fuelLiter, true);

  const groups: DetailGroup[] = [
    {
      key: 'powertrain',
      label: locale.powertrain,
      cells: [
        // Verbatim after the trim. A bare number is never suffixed "cc": the feed does not say what
        // unit it is.
        codedCell('engine', locale.engine, normalise(spec?.engineCode) || normalise(manufacturer?.engineCode), normalise(spec?.engine), source('engineCode')),
        { key: 'engineType', label: locale.engineType, role: 'word', text: normalise(spec?.engineType) },
        { key: 'cylinders', label: locale.cylinders, role: 'figure', text: normalise(spec?.cylinders, true) },
        { key: 'fuel', label: locale.fuel, role: 'word', text: normalise(spec?.fuel) },
        { key: 'fuelCapacity', label: locale.fuelCapacity, role: 'figure', text: capacity ? `${capacity} ${locale.litreUnit}` : '' },
        codedCell(
          'transmission',
          locale.transmission,
          normalise(spec?.transmissionCode) || normalise(manufacturer?.transmissionCode),
          normalise(spec?.transmission),
          source('transmissionCode'),
        ),
      ],
    },
    {
      key: 'body',
      label: locale.body,
      cells: [
        { key: 'class', label: locale.class, role: 'word', text: normalise(spec?.class) },
        { key: 'bodyType', label: locale.bodyType, role: 'word', text: bodyType },
        // One name per object: a style that repeats the body type is dropped rather than shown twice.
        { key: 'style', label: locale.style, role: 'word', text: same(style, bodyType) ? '' : style },
        { key: 'doors', label: locale.doors, role: 'figure', text: normalise(spec?.doors, true) },
        { key: 'steering', label: locale.steering, role: 'word', text: normalise(spec?.side) },
        { key: 'vehicleType', label: locale.vehicleType, role: 'word', text: normalise(spec?.lightHeavyType) },
      ],
    },
  ];

  return groups.map(group => ({ ...group, cells: group.cells.filter(cell => !cellIsEmpty(cell)) })).filter(group => group.cells.length > 0);
};

/**
 * What the row promises: the groups that will render and the count of cells that will appear. The
 * plural word is the locale's, composed with the figure — never a suffix on a stem.
 */
export const detailsSummary = (groups: DetailGroup[], locale: SpecificationLocale): { names: string; count: string } => {
  const count = groups.reduce((total, group) => total + group.cells.length, 0);

  return {
    names: groups.map(group => group.label).join(' · '),
    count: `— ${count} ${count === 1 ? locale.detailsOne : locale.detailsMany}`,
  };
};

/** The manufacturer's record as its block draws it: empty fields dropped, options in the order received. */
export type ManufacturerRecordView = {
  /** The host's label for where the record comes from and the day it was read, as one line. */
  origin: string;
  cells: SpecCell[];
  /** Options that carry a value. Names and values are the manufacturer's own and are shown as sent. */
  options: { name: string; value: string }[];
  /** Options with no value: the name alone is the fact. */
  flags: string[];
};

export const manufacturerRecordView = (
  record: SpecificationRecord | undefined,
  locale: SpecificationLocale,
  lang: string,
  isError: boolean,
): ManufacturerRecordView | undefined => {
  const manufacturer = manufacturerRecordOf(record, isError);
  if (!manufacturer) return undefined;

  const cells: SpecCell[] = [
    { key: 'katashiki', label: locale.katashiki, role: 'code', text: normalise(manufacturer.katashiki) },
    { key: 'catalogCode', label: locale.catalogCode, role: 'code', text: normalise(manufacturer.catalogCode) },
    { key: 'model', label: locale.model, role: 'word', text: normalise(manufacturer.modelDescription) },
    { key: 'productionDate', label: locale.productionDate, role: 'figure', text: productionMonth(manufacturer.productionDate, lang) },
    { key: 'engineCode', label: locale.engineCode, role: 'code', text: normalise(manufacturer.engineCode) },
    { key: 'transmissionCode', label: locale.transmissionCode, role: 'code', text: normalise(manufacturer.transmissionCode) },
    { key: 'exteriorColour', label: locale.exteriorColour, role: 'code', text: '', colour: colourOf(manufacturer.exteriorColor) },
    { key: 'interiorColour', label: locale.interiorColour, role: 'code', text: '', colour: colourOf(manufacturer.interiorColor) },
    { key: 'interiorTrimCode', label: locale.interiorTrimCode, role: 'code', text: normalise(manufacturer.interiorTrimCode) },
  ];

  const options = (manufacturer.options ?? []).map(option => ({ name: normalise(option?.name), value: normalise(option?.value) }));
  const read = formatDate(manufacturer.recordedAt, lang, { year: 'numeric', month: 'long', day: 'numeric' });

  return {
    origin: [normalise(manufacturer.source), read ? `${locale.recordRead} ${read}` : ''].filter(Boolean).join(' · '),
    cells: cells.filter(cell => !cellIsEmpty(cell)),
    options: options.filter(option => option.value),
    flags: options.filter(option => option.name && !option.value).map(option => option.name),
  };
};

/**
 * One labelled value, in the labelled-card form at every width: a record's fields are labelled
 * values, not columns. `blank` is the idle case — the box is kept with a non-breaking space, since
 * a dash would claim the record is empty for a vehicle that does not exist yet.
 *
 * `shift-skeleton` goes on this block and nothing else, with `resize-settle` beside it so the block
 * eases between the old and new value's height while the cover is up.
 */
const SpecCellView: FunctionalComponent<{ cell: SpecCell; blank: boolean; key?: string }> = ({ cell, blank }) => {
  const empty = cellIsEmpty(cell);

  return (
    <div class="spec-cell" data-label={cell.label}>
      {/* A real element rather than a ::before caption: generated content is announced by most
          screen readers, so the CSS caption plus the sr-only span the language suggests would be
          heard twice. The data-label stays as the stable hook. */}
      {/* A title is not under a cover, so one that can change keeps both wordings mounted and
          cross-fades between them. */}
      <span class={{ 'spec-cell-label': true, 'layer-stack': !!cell.titles }}>
        {cell.titles
          ? cell.titles.map(title => (
              <span class="layer" data-active={title === cell.label ? 'true' : 'false'}>
                {title}
              </span>
            ))
          : cell.label}
      </span>

      <span class="spec-value shift-skeleton resize-settle" data-role={empty ? 'empty' : cell.role}>
        <span class="spec-value-content" data-empty={blank ? 'true' : 'false'}>
          {blank ? ' ' : <SpecCellValue cell={cell} />}
          {/* Inside the value block, so it changes under the cover with the value it speaks for. */}
          {!!cell.source && !empty && <span class="spec-source-mark" role="img" title={cell.source} aria-label={cell.source} />}
        </span>
      </span>
    </div>
  );
};

const SpecCellValue: FunctionalComponent<{ cell: SpecCell }> = ({ cell }) => {
  if (cellIsEmpty(cell)) return <span>—</span>;

  if (cell.colour) {
    const { code, name } = cell.colour;

    return (
      <span class="spec-colour">
        {!!code && <code class="spec-colour-code">{code}</code>}
        {!!code && !!name && <span class="spec-colour-separator">{' · '}</span>}
        {!!name && <span class="spec-colour-name">{name}</span>}
      </span>
    );
  }

  if (cell.description)
    return (
      <span class="spec-coded">
        <span class="spec-value-text">{cell.text}</span>
        <span class="spec-coded-separator">{' · '}</span>
        <span class="spec-coded-description">{cell.description}</span>
      </span>
    );

  return (
    <span>
      <span class="spec-value-text">{cell.text}</span>
      {/* The two model years are columns of one record and the panel cannot adjudicate which is the
          typo: showing one would assert it, hiding the other would hide a fact that decides parts
          and campaign eligibility. No hue and no glyph — a data-quality fault is not a verdict. */}
      {!!cell.note && <span class="spec-value-note">{cell.note}</span>}
    </span>
  );
};

/** The head's statement: what the vehicle is, in the distributor's words or what the VIN says (model and year). Empty in every other state the panel may not speak for. */
export const headStatement = (record: SpecificationRecord | undefined, readable: boolean, decoded?: DecodedValues) => ({
  value: readable ? headValue(record) : (decoded?.model ?? ''),
  year: readable ? modelYearOf(record).year : decoded?.year,
  // The grade is the variant *description*. Never `identifiers.variant`: that is a code, and codes
  // are the body's — the head reads the words, the body reads the codes.
  grade: readable ? normalise(record?.vehicleSpecification?.variantDescription) : '',
});

/**
 * The build record for one vehicle, in the component design language.
 *
 * The head is the statement — "Model: TALORA · 2024", the grade beside it — because a head that
 * reads "Vehicle Specification" says nothing about the vehicle, and on a record panel the pill says
 * nothing when there are records to show. The strip names what is below it. The body is the
 * evidence: the codes the words were resolved from.
 *
 * Every state is a different content of the same three parts, and the panel owns no in-flight
 * treatment above the strip — the wrapper's `.loading` drops the head's content out of the band and
 * raises its spinner, so nothing here has a loading state of its own.
 */
export const VehicleSpecificationPanel: FunctionalComponent<Props> = props => {
  const { locale, record, error, loading, leaving = false, verdict, lang, groups, retainedGroups, detailsOpen, onToggleDetails } = props;
  const { manufacturerRecord, retainedRecord, recordOpen, onToggleRecord } = props;

  const vehicleLoaded = !!record?.vin && !error;
  /**
   * Whether the panel may speak for this vehicle at all. An unauthorized VIN reads blank
   * *whatever the DTO carries*: the distributor has no record of it, so nothing in the response is
   * the distributor's to assert. `decoded` is the one exception, and its pill says what it is.
   */
  const readable = vehicleLoaded && record?.isAuthorized !== false;
  const decoded = decodedValues(record, !!error);
  const statement = headStatement(record, readable, decoded);
  const cells = identityCells(record, locale, lang, readable, decoded);

  // Two empties, two meanings: before any lookup the values keep their box with a blank, because a
  // dash would say "the record has nothing here" about a vehicle that does not exist yet.
  // Idle look before a lookup, after a failed one, and for a vehicle not in the distributor's records:
  // the pill says which (owner, 2026-10-25), the values stay blank rather than dashed.
  const blank = !readable;

  // The shell carries the summary row and the region; it shuts when the vehicle has no tier-2 value
  // at all, so "nothing renders" is true and it got there by sliding. The region inside it carries
  // the groups and answers to the reader. A lookup does NOT shut them (owner, 2026-10-25): the
  // groups stay where they are with their values under the skeleton, the next vehicle's values
  // land under it, and the block shuts only if the answer has no details -- still covered
  // (`held`), since the values in it are the last vehicle's. A clear shuts it at once.
  const shown = groups.length ? groups : retainedGroups;
  const shellOpen = groups.length > 0 && !leaving;
  const regionOpen = shellOpen && detailsOpen;
  const held = !groups.length && retainedGroups.length > 0;
  const summary = detailsSummary(shown, locale);

  // The manufacturer's record is a block of the same kind: a shell that shuts over the outgoing
  // content when the next vehicle has none, and a region inside it that answers to the reader.
  const shownRecord = manufacturerRecord ?? retainedRecord;
  const recordShellOpen = !!manufacturerRecord && !leaving;
  const recordRegionOpen = recordShellOpen && recordOpen;
  const recordHeld = !manufacturerRecord && !!retainedRecord;
  // The sentence the pill is short for, only where the record is all the panel has.
  const noticeOpen = !!decoded?.manufacturer && !leaving;

  return (
    <section class="spec-card" data-verdict={verdict.state} data-phase={loading ? 'busy' : 'settled'}>
      <header class="spec-head lookup-head-band">
        <div class="spec-main lookup-head-content">
          {/* One paragraph, so bidi orders the label, the value and the year for the locale without
              the panel doing anything; the colon and the middle dot are neutral characters. */}
          <p class="spec-title">
            <span class="spec-title-label">{locale.model}:</span> <strong class="spec-title-value">{statement.value || '—'}</strong>
            {statement.year !== undefined && <span class="spec-title-year">{` · ${statement.year}`}</span>}
          </p>

          {/* The grade is inline, not a second line, so the band is the family's 58px for every
              vehicle (owner, 2026-09-20). A vehicle without one keeps the slot and its flex share
              and simply goes invisible, so moving between vehicles never resizes the head. */}
          <div class="spec-grade-slot" data-empty={statement.grade ? 'false' : 'true'} aria-hidden={statement.grade ? null : 'true'}>
            <p class="spec-grade" title={statement.grade || null}>
              {statement.grade || ' '}
            </p>
          </div>
        </div>

        <div class="lookup-summary lookup-head-content">
          <StatusBadge state={verdict.state} text={verdict.text} />
        </div>

        <LookupHeadWait />
      </header>

      {/* lookup-slide: the region under the head that travels on a composite's tab switch, clipped
          so it passes under the head, never over it. A plain div, never a .collapsible — one
          transition list would replace the other depending on source order. */}
      <div class="lookup-slide-clip">
        <div class="spec-under-head lookup-slide">
          {/* The words never change, so the band stays mounted and only its row opens and shuts. */}
          <div class="spec-record-notice collapsible" data-open={noticeOpen ? 'true' : 'false'} aria-hidden={noticeOpen ? null : 'true'}>
            <div class="collapsible-body">
              <p class="spec-record-notice-band shift-sheen">
                <InfoIcon class="spec-record-notice-icon" />
                <span>{locale.manufacturerRecordNotice}</span>
              </p>
            </div>
          </div>

          {/* The grid's title, and a fixed one: the eight labelled cells below are the same in every
              state, so it is never covered and never swapped for something else. */}
          <div class="spec-lead">
            <span class="spec-lead-caption-label">{locale.identity}</span>
          </div>

          {/* Tier 1 — the fixed structure. It never shuts: the same eight titled slots exist
              whatever the answer is, so in flight they are anchors with their values covered where
              they stand, and nothing but the values moves. */}
          <div class="spec-identity" role="group" aria-label={locale.identity}>
            {cells.map(cell => (
              <SpecCellView key={cell.key} cell={cell} blank={blank && cellIsEmpty(cell)} />
            ))}
          </div>

          {/* Tier 2 — the variable structure, in two nested collapsibles. The shell carries the
              recessed band, its top rule, the summary row and the region, so a vehicle with no
              details has no block at all and got there by sliding rather than by vanishing. */}
          <div
            class={{ 'spec-details': true, 'collapsible': true, 'loading': held }}
            data-open={shellOpen ? 'true' : 'false'}
            data-empty={groups.length ? 'false' : 'true'}
            aria-hidden={shellOpen ? null : 'true'}
          >
            <div class="collapsible-body">
              {/* The whole row is the control: the names and count are the promise it acts on, and
                  a 30px mark is a smaller target than the row it belongs to. */}
              <button
                type="button"
                class="spec-details-summary"
                aria-expanded={regionOpen ? 'true' : 'false'}
                aria-controls="spec-details-region"
                title={regionOpen ? locale.collapseDetails : locale.expandDetails}
                aria-label={regionOpen ? locale.collapseDetails : locale.expandDetails}
                onClick={onToggleDetails}
              >
                <span class="spec-details-caption">
                  <span class="spec-details-names">{summary.names}</span>
                  <span class="spec-details-count">{summary.count}</span>
                </span>

                {/* The SSC trace button's geometry, with a chevron rather than the question mark,
                    which here means "why this status?". A span: the row around it is the button. */}
                <span class="spec-details-button" aria-hidden="true">
                  <ArrowIcon class="spec-details-chevron" />
                </span>
              </button>

              <div id="spec-details-region" class="collapsible" data-open={regionOpen ? 'true' : 'false'} aria-hidden={regionOpen ? null : 'true'}>
                <div class="collapsible-body">
                  {shown.map(group => (
                    <section class="spec-group" data-group={group.key} key={group.key} role="group" aria-label={group.label}>
                      <span class="spec-group-label">{group.label}</span>
                      <div class="spec-group-grid">
                        {group.cells.map(cell => (
                          <SpecCellView key={cell.key} cell={cell} blank={false} />
                        ))}
                      </div>
                    </section>
                  ))}
                </div>
              </div>
            </div>
          </div>

          {/* The manufacturer's record of the VIN: a second source, so it has a block of its own
              under the distributor's and never mixes into the grid above. */}
          <div
            class={{ 'spec-record': true, 'collapsible': true, 'loading': recordHeld }}
            data-open={recordShellOpen ? 'true' : 'false'}
            data-empty={manufacturerRecord ? 'false' : 'true'}
            aria-hidden={recordShellOpen ? null : 'true'}
          >
            <div class="collapsible-body">
              {/* Named by its own words, so it needs no label: the title and the source are the row. */}
              <button type="button" class="spec-record-summary" aria-expanded={recordRegionOpen ? 'true' : 'false'} aria-controls="spec-record-region" onClick={onToggleRecord}>
                <span class="spec-record-caption">
                  <span class="spec-record-title">
                    {/* The key to the mark on a cell above that was filled from this record. */}
                    <span class="spec-source-mark" aria-hidden="true" />
                    {locale.manufacturerRecord}
                  </span>
                  <span class="spec-record-origin shift-skeleton">{shownRecord?.origin ? `— ${shownRecord.origin}` : ''}</span>
                </span>

                <span class="spec-record-button" aria-hidden="true">
                  <ArrowIcon class="spec-record-chevron" />
                </span>
              </button>

              <div id="spec-record-region" class="collapsible" data-open={recordRegionOpen ? 'true' : 'false'} aria-hidden={recordRegionOpen ? null : 'true'}>
                <div class="collapsible-body">
                  {!!shownRecord?.cells.length && (
                    <section class="spec-group" data-group="recordFields" role="group" aria-label={locale.manufacturerRecord}>
                      <div class="spec-group-grid">
                        {shownRecord.cells.map(cell => (
                          <SpecCellView key={cell.key} cell={cell} blank={false} />
                        ))}
                      </div>
                    </section>
                  )}

                  {!!shownRecord && shownRecord.options.length > 0 && (
                    <section class="spec-group" data-group="recordOptions" role="group" aria-label={locale.recordOptions}>
                      <span class="spec-group-label">{locale.recordOptions}</span>

                      {/* The column heads, once per column; the dt/dd pairs already say which is which. */}
                      <div class="spec-record-options spec-record-options-head" aria-hidden="true">
                        {(shownRecord.options.length > 1 ? ['first', 'second'] : ['first']).map(column => (
                          <div class="spec-record-option spec-record-option-head" data-column={column} key={column}>
                            <span>{locale.recordOptionName}</span>
                            <span>{locale.recordOptionDetails}</span>
                          </div>
                        ))}
                      </div>

                      <dl class="spec-record-options">
                        {shownRecord.options.map((option, index) => (
                          <div class="spec-record-option" key={`${index}-${option.name}`}>
                            <dt class="spec-record-option-name shift-skeleton">{option.name}</dt>
                            <dd class="spec-record-option-value shift-skeleton">{option.value}</dd>
                          </div>
                        ))}
                      </dl>
                    </section>
                  )}

                  {/* Options with no value: the name alone is the fact, so they are chips under a heading of their own. */}
                  {!!shownRecord && shownRecord.flags.length > 0 && (
                    <section class="spec-group" data-group="recordFlags" role="group" aria-label={locale.recordFlags}>
                      <span class="spec-group-label">{locale.recordFlags}</span>
                      <ul class="spec-record-flags">
                        {shownRecord.flags.map((flag, index) => (
                          <li class="spec-record-flag shift-skeleton" key={`${index}-${flag}`}>
                            {flag}
                          </li>
                        ))}
                      </ul>
                    </section>
                  )}
                </div>
              </div>
            </div>
          </div>
        </div>
      </div>
    </section>
  );
};
