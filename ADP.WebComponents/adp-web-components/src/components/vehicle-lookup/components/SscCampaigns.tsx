import { FunctionalComponent, h } from '@stencil/core';
import { InferType } from 'yup';

import sscSchema from '~locales/vehicleLookup/ssc/type';
import { SscDTO } from '~types/generated/vehicle-lookup/ssc-dto';
import { SscRepairTraceDTO } from '~types/generated/vehicle-lookup/ssc-repair-trace-dto';
import { SscRepairTraceLaborLineDTO } from '~types/generated/vehicle-lookup/ssc-repair-trace-labor-line-dto';
import { SscRepairTraceWarrantyClaimDTO } from '~types/generated/vehicle-lookup/ssc-repair-trace-warranty-claim-dto';

import { LookupHeadWait, VerdictState } from '~features/vehicle-info-layout';
import { CarFrontIcon } from '~assets/car-front-icon';
import { SearchIcon } from '~assets/search-icon';
import { WrenchIcon } from '~assets/wrench-icon';
import { InfoIcon } from '~assets/info-icon';

import { BADGE_GLYPHS } from './glyphs';

export type SscLocale = InferType<typeof sscSchema>;

type RepairSource = SscDTO['repairSource'];

/** The manufacturer's answer for a vehicle the distributor has no record of. */
export type ManufacturerCheckStatus = 'noRecall' | 'recallExists' | 'noApplicableVehicleFound';

/** Identifies a campaign row across renders. Campaign codes are expected to be unique per vehicle; the index guards the odd feed that repeats one. */
export const sscTraceKey = (item: SscDTO | undefined, index: number) => `${item?.sscCode ?? ''}#${index}`;

/** What the card's body — everything below the lead strip — holds. */
export type BodyKind = 'rows' | 'clear' | 'check' | 'answer' | 'error' | 'run' | 'none';

/** What the lead strip — the band between the card's header and its body — shows. */
export type LeadKind = 'columns' | 'notice';

/**
 * `neutral` is a statement without a verdict; `attention` is a required action not taken yet — the
 * check was not run — and has a hue of its own so it is never read as a verdict or as a statement.
 * The type is the wrapper's (it paints the accent from it); re-exported here for this panel's specs.
 */
export type { VerdictState };

export type PanelVerdict = { state: VerdictState; text: string };

type Tone = 'positive' | 'negative' | 'neutral' | 'attention';

/** Everything the panel's verdict, lead and body are decided from. */
export type PanelState = {
  locale: SscLocale;
  vehicleLoaded: boolean;
  /**
   * `isAuthorized` of the loaded vehicle. `false` means the distributor has no record of it, and
   * then nothing in `campaigns` may be shown or summarised — see the invariant on `panelVerdict`.
   */
  authorized?: boolean;
  /** Undefined until a vehicle is loaded; an empty list on an authorized vehicle means it is clear. */
  campaigns?: SscDTO[];
  /**
   * The other panels show a vehicle but this panel's own lookup was not run for it (a wrapper with
   * `sscQueryString` only counts the SSC tab's own request as a campaign check). Nothing is known,
   * so the panel says so and offers to run the check — it must never look like "no campaigns".
   */
  skipped: boolean;
  /**
   * Whether the manufacturer check is offered for the loaded vehicle. Always, where the stand-in
   * widget is in use (development, `mockRecaptcha`); in production only when the host configured
   * a reCAPTCHA site key — without one the panel can do no more than say the vehicle is not in the
   * records, and must not pretend otherwise.
   */
  checkAvailable: boolean;
  /** The manufacturer's answer, once it arrived. */
  checkStatus?: ManufacturerCheckStatus | null;
  /** The lookup failed: the translated message, carried by the pill in the negative tone. */
  error?: string;
  /** For the vehicle's owner: open campaigns only, without labor codes and parts. */
  customerMode?: boolean;
};

type Props = PanelState & {
  /** A lookup is in flight, or the panel is being cleared: the head leaves and the body shuts; the strip keeps its headings. */
  loading: boolean;
  /** The manufacturer check is in flight: the strip shows its headings between the old notice and the answer; the body stays open on the widget and its spinner. */
  checking: boolean;
  /**
   * What the body keeps rendering while it is shut — the content on its way out, so it slides away
   * instead of vanishing. The owner remembers the last non-empty body and drops it once shut.
   */
  retainedBody: BodyKind;
  onRunLookup: () => void;
  showTrace: boolean;
  openTraceKey?: string;
  traces: Record<string, SscRepairTraceDTO>;
  traceLoading: boolean;
  traceError?: string;
  onToggleTrace: (key: string) => void;
};

const same = (a?: string, b?: string) => (a || '').trim().toUpperCase() === (b || '').trim().toUpperCase();

const campaignsOf = (campaigns?: SscDTO[], customerMode?: boolean) => (campaigns || []).filter(item => item && !(customerMode && item.repaired));

/**
 * The row whose evidence drawer is open: the wanted trace once there is something to show — the
 * evidence, or the failure to get it. While it is being fetched the row's button spins instead and
 * the drawer stays shut, so it never swaps a spinner for content mid-air. The owner watches this to
 * bring the row into view as the drawer opens.
 */
export const openDrawerKey = ({
  campaigns,
  showTrace,
  openTraceKey,
  traces,
  traceLoading,
}: Pick<Props, 'campaigns' | 'showTrace' | 'openTraceKey' | 'traces' | 'traceLoading'>): string | undefined => {
  if (!showTrace || !openTraceKey) return undefined;

  const items = campaignsOf(campaigns);
  const index = items.findIndex((item, i) => sscTraceKey(item, i) === openTraceKey);
  if (index < 0) return undefined;

  const trace = traces[openTraceKey] || items[index].trace;
  return !trace && traceLoading ? undefined : openTraceKey;
};

/**
 * What the panel is allowed to assert about the vehicle, and in which colour.
 *
 * THE INVARIANT THIS ENCODES — read before touching it:
 *
 * Campaign status is a legal matter, and this panel must never give a verdict it has not earned.
 * There are two separate paths and a vehicle is on exactly one of them:
 *
 *  1. An AUTHORIZED vehicle (`isAuthorized !== false`) is in the distributor's records. Its
 *     campaigns are the list in `campaigns`; an empty list is a genuine "no campaign affects this
 *     vehicle" — the distributor looked and found none.
 *
 *  2. An UNAUTHORIZED vehicle (`isAuthorized === false`) is NOT in the distributor's records. The
 *     distributor knows nothing about its campaigns, so an empty `campaigns` here is *absence of
 *     data*, not a clean bill. The only verdict available is the manufacturer's own answer, obtained
 *     through the reCAPTCHA-gated check, and it is a yes/no with no list behind it. Until that answer
 *     arrives the panel says "not in the distributor's records" and nothing more — never a green
 *     "no campaign", never a table, never a count. A `campaigns` list on an unauthorized vehicle is a
 *     data fault (the server derives `isAuthorized` partly *from* having SSC records) and is ignored
 *     rather than displayed next to the check.
 *
 * And a third case that is neither: the lookup was SKIPPED for this panel (`skipped`). The other
 * panels show the vehicle, this one holds nothing, and it says "not checked yet" and offers the
 * check — a blank panel would read as "no campaigns", which is the same lie as case 2's.
 *
 * Two sessions independently built a green "no campaign" out of an empty list before this was
 * written down; `SscCampaigns.spec.tsx` now fails if it happens again.
 */
export const panelVerdict = ({ locale, vehicleLoaded, authorized, campaigns, checkStatus, skipped, error, customerMode }: PanelState): PanelVerdict => {
  if (error) return { state: 'negative', text: error };
  if (!vehicleLoaded) return skipped ? { state: 'attention', text: locale.skipped } : { state: 'idle', text: '' };

  if (authorized === false) {
    switch (checkStatus) {
      case 'recallExists':
        return { state: 'negative', text: locale.pendingCampaign };
      case 'noRecall':
        return { state: 'positive', text: locale.noPendingCampaign };
      case 'noApplicableVehicleFound':
        return { state: 'neutral', text: locale.vehicleNotFound };
      default:
        return { state: 'neutral', text: locale.notInRecords };
    }
  }

  const items = campaignsOf(campaigns, customerMode);
  const openCount = items.filter(item => !item.repaired).length;

  if (items.length === 0) return { state: 'positive', text: locale.noPendingCampaign };
  if (customerMode) return { state: 'negative', text: locale.pendingCampaign };

  return { state: openCount > 0 ? 'negative' : 'positive', text: `${openCount} ${locale.open} · ${items.length - openCount} ${locale.repaired}` };
};

/** What belongs below the lead strip for this state; `none` shuts the body. */
export const panelBody = ({ vehicleLoaded, authorized, campaigns, checkAvailable, checkStatus, skipped, customerMode, error }: PanelState): BodyKind => {
  if (error) return 'error';
  if (!vehicleLoaded) return skipped ? 'run' : 'none';
  // A customer told "pending" without a campaign list gets the note alone; a picture would only alarm.
  if (authorized === false) return checkStatus ? (customerMode && checkStatus === 'recallExists' ? 'none' : 'answer') : checkAvailable ? 'check' : 'none';
  return campaignsOf(campaigns, customerMode).length > 0 ? 'rows' : 'clear';
};

/**
 * The strip is the column headings whenever the answer cannot change them: before a lookup, while
 * one is in flight (or the manufacturer check is) and above a list. The columns are the same for
 * every vehicle, so there is nothing to skeletonise (owner, F1). Only an outcome without a list
 * replaces them with a notice: a clear vehicle, an unauthorized one, the manufacturer's answer, a
 * skipped check, a failed lookup. In flight wins over everything, so the swap from one notice to
 * the next is a cross-fade through the headings, never a pop.
 */
export const panelLead = (state: PanelState, busy: boolean): LeadKind => {
  if (busy) return 'columns';
  if (state.error) return 'notice';
  if (!state.vehicleLoaded && !state.skipped) return 'columns';
  return panelBody(state) === 'rows' ? 'columns' : 'notice';
};

/** The notice the lead strip carries — null above a list, where the headings speak instead. A failed lookup is the one negative sentence, in the pill's words. */
const leadNotice = ({
  locale,
  vehicleLoaded,
  authorized,
  campaigns,
  skipped,
  checkAvailable,
  checkStatus,
  error,
  customerMode,
}: PanelState): { tone: Tone; text: string } | null => {
  if (error) return { tone: 'negative', text: error };
  if (!vehicleLoaded) return skipped ? { tone: 'attention', text: locale.skippedNotice } : null;

  if (authorized === false) {
    switch (checkStatus) {
      case 'recallExists':
        return { tone: 'negative', text: locale.recallExists };
      case 'noRecall':
        return { tone: 'positive', text: locale.noRecall };
      case 'noApplicableVehicleFound':
        return { tone: 'neutral', text: locale.noApplicableVehicleFound };
      default:
        return { tone: 'neutral', text: checkAvailable ? locale.unauthorizedCheck : locale.unauthorizedNoCheck };
    }
  }

  // A hidden repaired campaign did affect the vehicle, so a customer is only told that none is pending.
  if (campaignsOf(campaigns, customerMode).length === 0) return { tone: 'positive', text: customerMode ? locale.noRecall : locale.noCampaigns };

  return null;
};

const ANSWER_TONE: Record<ManufacturerCheckStatus, Tone> = { recallExists: 'negative', noRecall: 'positive', noApplicableVehicleFound: 'neutral' };

const Glyph = ({ kind, className }: { kind: keyof typeof BADGE_GLYPHS; className: string }) => (
  <svg class={className} viewBox="0 0 512 512" aria-hidden="true" focusable="false">
    <path fill="currentColor" d={BADGE_GLYPHS[kind]} />
  </svg>
);

const BADGE_GLYPH: Record<VerdictState, keyof typeof BADGE_GLYPHS | null> = { positive: 'positive', negative: 'negative', neutral: 'question', attention: 'alert', idle: null };

const TONE_GLYPH: Record<Tone, keyof typeof BADGE_GLYPHS> = { positive: 'positive', negative: 'negative', neutral: 'question', attention: 'alert' };

/**
 * The split-cap verdict pill shared with the warranty timeline: a solid cap carrying the glyph
 * against a tinted body. Rendered only when it has words: idle asserts nothing and shows nothing
 * (owner, 2026-09-21); neutral is a statement without a verdict ("not in the records"). No
 * transitions of its own — the head's content is out of the band while the verdict changes.
 */
const StatusBadge = ({ state, text }: { state: VerdictState; text: string }) => {
  if (state === 'idle' || !text) return null;
  const glyph = BADGE_GLYPH[state];

  return (
    <span class={`status-badge is-${state}`}>
      <svg class="badge-icon" viewBox="0 0 512 512" aria-hidden="true" focusable="false">
        {glyph && <path fill="currentColor" d={BADGE_GLYPHS[glyph]} />}
      </svg>
      <span>{text}</span>
    </span>
  );
};

type ChipTone = 'accent' | 'neutral' | 'positive' | 'negative';

const Chip = ({ tone, text, note, title, icon }: { tone: ChipTone; text: string; note?: string; title?: string; icon?: 'positive' | 'negative' }) => (
  <span class={`ssc-chip is-${tone}`} title={title}>
    {icon && <Glyph kind={icon} className="chip-icon" />}
    <span class="chip-text">{text}</span>
    {note && <span class="chip-note">{note}</span>}
  </span>
);

const sourceLabel = (source: RepairSource | undefined, locale: SscLocale): string | undefined => {
  switch (source) {
    case 'SSCRecord':
      return locale.sourceSSCRecord;
    case 'WarrantyClaim':
      return locale.sourceWarrantyClaim;
    case 'ServiceHistory':
      return locale.sourceServiceHistory;
    default:
      return undefined;
  }
};

const RepairStatus = ({ item, locale }: { item: SscDTO; locale: SscLocale }) => {
  const source = item.repaired ? sourceLabel(item.repairSource, locale) : undefined;
  const text = item.repaired ? (item.repairDate ? `${locale.repaired} · ${item.repairDate}` : locale.repaired) : locale.open;

  return (
    <div class="ssc-status-cell">
      <StatusBadge state={item.repaired ? 'positive' : 'negative'} text={text} />
      {source && <span class="ssc-status-source">{source}</span>}
    </div>
  );
};

/** Three availability states, matching the repair-status icon language: in stock, not in stock, and not checked (neutral, no icon). */
const PartChip = ({ partNumber, isAvailable, locale }: { partNumber: string; isAvailable?: boolean; locale: SscLocale }) => {
  if (isAvailable === true) return <Chip tone="positive" icon="positive" text={partNumber} title={locale.partAvailable} />;
  if (isAvailable === false) return <Chip tone="negative" icon="negative" text={partNumber} title={locale.partUnavailable} />;
  return <Chip tone="neutral" text={partNumber} title={locale.partNotChecked} />;
};

/**
 * An outcome without a list gets a picture: the car on a halo, with the verdict's glyph as its badge. A
 * failed lookup is about the search, not the vehicle, so it gets the magnifier instead of a car.
 */
const LookupArt = ({ tone, failed = false, service = false }: { tone: Tone; failed?: boolean; service?: boolean }) => (
  <div class={{ 'ssc-art': true, [`is-${tone}`]: !service, 'is-service': service }} aria-hidden="true">
    <span class="ssc-art-halo">
      {failed ? <SearchIcon class="ssc-art-icon" /> : <CarFrontIcon class="ssc-art-icon" />}
      <span class="ssc-art-badge">
        {service ? <WrenchIcon class="ssc-art-badge-wrench" /> : <Glyph kind={failed ? 'alert' : TONE_GLYPH[tone]} className="ssc-art-badge-icon" />}
      </span>
    </span>
  </div>
);

/** A region the card gains and loses. The grid track animates so it slides rather than pops (lookup-motion.css). */
const Collapsible: FunctionalComponent<{ open: boolean; className?: string }> = ({ open, className }, children) => (
  <div class={{ collapsible: true, [className ?? '']: !!className }} data-open={open ? 'true' : 'false'} aria-hidden={open ? null : 'true'}>
    <div class="collapsible-body">{children}</div>
  </div>
);

const EvidencePill = ({ positive, text }: { positive: boolean; text: string }) => (
  <span class={{ 'evidence-pill': true, 'is-positive': positive, 'is-negative': !positive }}>
    <Glyph kind={positive ? 'positive' : 'negative'} className="evidence-pill-icon" />
    <span>{text}</span>
  </span>
);

const MatchedCode = ({ laborCode, campaignLaborCode, locale }: { laborCode: string; campaignLaborCode: string; locale: SscLocale }) => (
  <span>
    {locale.traceMatchedCode} <code class="trace-code">{laborCode}</code>
    {!same(laborCode, campaignLaborCode) && (
      <span class="trace-muted">
        {' '}
        ({locale.traceInterchangeableWith} <code class="trace-code">{campaignLaborCode}</code>)
      </span>
    )}
  </span>
);

const ClaimEvidence = ({ claim, locale }: { claim: SscRepairTraceWarrantyClaimDTO; locale: SscLocale }) => (
  <li class={{ 'trace-item': true, 'is-selected': claim.selected, 'is-dim': !claim.matches && !claim.selected }}>
    <div class="trace-item-head">
      <strong class="trace-item-title">
        {locale.traceClaim} {claim.claimNumber || claim.dealerClaimNumber || '—'}
      </strong>
      <EvidencePill positive={claim.statusQualifies} text={`${claim.claimStatus} · ${claim.statusQualifies ? locale.traceStatusQualifies : locale.traceStatusNotQualifies}`} />
      {claim.repairCompletionDate && (
        <span class="trace-date">
          {locale.traceCompleted} {claim.repairCompletionDate}
        </span>
      )}
      {claim.selected && <span class="trace-decided">{locale.traceDecided}</span>}
    </div>
    <ul class="trace-facts">
      {claim.campaignCodeInComment && <li class="is-hit">{locale.traceCampaignInComment}</li>}
      {(claim.matchedLaborCodes || []).map(match => (
        <li class="is-hit" key={match.laborCode}>
          <MatchedCode laborCode={match.laborCode} campaignLaborCode={match.campaignLaborCode} locale={locale} />
        </li>
      ))}
      {!claim.matches && <li class="is-miss">{locale.traceNoReference}</li>}
    </ul>
  </li>
);

const LineEvidence = ({ line, locale }: { line: SscRepairTraceLaborLineDTO; locale: SscLocale }) => (
  <li class={{ 'trace-item': true, 'is-selected': line.selected }}>
    <div class="trace-item-head">
      <strong class="trace-item-title">
        {locale.traceInvoice} {line.invoiceNumber || '—'}
      </strong>
      <EvidencePill
        positive={line.statusQualifies}
        text={`${locale.traceInvoiceStatus} ${line.invoiceStatus || '—'}${line.orderStatus ? ` · ${locale.traceOrderStatus} ${line.orderStatus}` : ''} · ${line.statusQualifies ? locale.traceStatusQualifies : locale.traceStatusNotQualifies}`}
      />
      {line.invoiceDate && <span class="trace-date">{line.invoiceDate}</span>}
      {line.selected && <span class="trace-decided">{locale.traceDecided}</span>}
    </div>
    <ul class="trace-facts">
      <li class="is-hit">
        <MatchedCode laborCode={line.laborCode} campaignLaborCode={line.campaignLaborCode} locale={locale} />
      </li>
    </ul>
  </li>
);

const verdictText = (source: RepairSource | undefined, locale: SscLocale) => {
  switch (source) {
    case 'SSCRecord':
      return locale.traceVerdictSSCRecord;
    case 'WarrantyClaim':
      return locale.traceVerdictWarrantyClaim;
    case 'ServiceHistory':
      return locale.traceVerdictServiceHistory;
    default:
      return locale.traceVerdictOpen;
  }
};

const DecidedMark = ({ locale }: { locale: SscLocale }) => (
  <span class="trace-step-decided">
    <Glyph kind="positive" className="trace-step-decided-icon" />
    {locale.traceDecided}
  </span>
);

/**
 * The evidence behind one campaign's verdict, in the order the evaluator consulted it. Each of the
 * three sources is a numbered step; the one that decided is marked, and the ones that could not
 * are shown with why — a rejected claim, an un-invoiced job — so the reader sees the near misses,
 * not only the hit. Loading is not shown here: the drawer only opens once there is something to
 * show, and the row's button spins meanwhile, so the drawer never swaps its content mid-air.
 */
const SscTrace: FunctionalComponent<{ locale: SscLocale; item: SscDTO; trace?: SscRepairTraceDTO; error?: string }> = ({ locale, item, trace, error }) => {
  if (!trace)
    return (
      <div class="ssc-trace">
        <div class="trace-head">
          <span class="trace-label">{locale.traceTitle}</span>
          <span class="trace-head-code">{item.sscCode}</span>
        </div>
        <div class={{ 'ssc-trace-status': true, 'is-error': !!error }}>{error || locale.traceUnavailable}</div>
      </div>
    );

  const source = trace.repairSource;
  const repaired = source && source !== 'None';
  const claims = trace.warrantyClaims || [];
  const lines = trace.serviceHistoryLaborLines || [];

  return (
    <div class="ssc-trace" data-source={source || 'None'}>
      <div class="trace-head">
        <span class="trace-label">{locale.traceTitle}</span>
        <span class="trace-head-code">{item.sscCode}</span>
      </div>

      <div class={{ 'trace-verdict': true, 'is-positive': repaired, 'is-negative': !repaired }}>
        <Glyph kind={repaired ? 'positive' : 'negative'} className="trace-verdict-icon" />
        <strong>{verdictText(source, locale)}</strong>
        {repaired && item.repairDate && <span class="trace-verdict-date">{item.repairDate}</span>}
      </div>

      <p class="trace-order">{locale.traceOrder}</p>

      <div class="trace-codes">
        <span class="trace-label">{locale.traceCodes}</span>
        <div class="ssc-chips">
          {(trace.campaignLaborCodes || []).map(code => (
            <Chip tone="accent" text={code} title={locale.traceCampaignCode} />
          ))}
          {(trace.interchangeableLaborCodes || []).map(alternative => (
            <Chip
              tone="neutral"
              text={alternative.laborCode}
              note={`↔ ${alternative.campaignLaborCode}`}
              title={`${locale.traceInterchangeableWith} ${alternative.campaignLaborCode}`}
            />
          ))}
        </div>
      </div>

      <ol class="trace-steps">
        <li class="trace-step" data-decided={source === 'SSCRecord' ? 'true' : 'false'}>
          <div class="trace-step-head">
            <span class="trace-step-index">1</span>
            <span class="trace-step-title">{locale.traceRecord}</span>
            {source === 'SSCRecord' && <DecidedMark locale={locale} />}
          </div>
          <div class="trace-step-body">
            {trace.recordRepairDate ? (
              <span class="trace-kv">
                <span>{locale.traceRecordDate}</span>
                <strong>{trace.recordRepairDate}</strong>
              </span>
            ) : (
              <span class="trace-muted">{locale.traceRecordNone}</span>
            )}
          </div>
        </li>

        <li class="trace-step" data-decided={source === 'WarrantyClaim' ? 'true' : 'false'}>
          <div class="trace-step-head">
            <span class="trace-step-index">2</span>
            <span class="trace-step-title">{locale.traceClaims}</span>
            <span class="trace-count">{claims.length}</span>
            {source === 'WarrantyClaim' && <DecidedMark locale={locale} />}
          </div>
          <div class="trace-step-body">
            {claims.length === 0 ? (
              <span class="trace-muted">{locale.traceClaimsNone}</span>
            ) : (
              <ul class="trace-evidence">
                {claims.map(claim => (
                  <ClaimEvidence claim={claim} locale={locale} />
                ))}
              </ul>
            )}
          </div>
        </li>

        <li class="trace-step" data-decided={source === 'ServiceHistory' ? 'true' : 'false'}>
          <div class="trace-step-head">
            <span class="trace-step-index">3</span>
            <span class="trace-step-title">{locale.traceHistory}</span>
            <span class="trace-count">
              {trace.serviceHistoryLaborLinesExamined} {locale.traceLinesExamined} · {lines.length} {locale.traceLinesMatched}
            </span>
            {source === 'ServiceHistory' && <DecidedMark locale={locale} />}
          </div>
          <div class="trace-step-body">
            {lines.length === 0 ? (
              <span class="trace-muted">{locale.traceHistoryNone}</span>
            ) : (
              <ul class="trace-evidence">
                {lines.map(line => (
                  <LineEvidence line={line} locale={locale} />
                ))}
              </ul>
            )}
          </div>
        </li>
      </ol>
    </div>
  );
};

/**
 * The campaigns of one vehicle. The panel is three fixed parts, and every state is a different
 * content of the same three — nothing is added to or removed from the panel between states, which
 * is what lets every change be a movement (the rule is in lookup-motion.css). The card around
 * them — paper, border, shadow and the accent bar — is the wrapper's; the owner hands it
 * `panelVerdict(...).state` for the accent, and `.ssc-card` keeps the same verdict and phase as
 * data attributes for the rules inside:
 *
 *  - the header: the title and the verdict pill. Idle the pill is a blank shape; in flight it
 *    carries the sheen; settled it names the verdict.
 *  - the lead strip: one band that is the column headings (idle, in flight, above a list — they
 *    are the same for every vehicle, so the answer cannot change them) or a notice (everything the
 *    panel has to say in a sentence when there is no list — not in the records, the manufacturer's
 *    answer, no campaign affects this vehicle, the check was skipped, the lookup failed). The two
 *    are layers of one cell and cross-fade; the strip never changes height.
 *  - the body: a region that slides open and shut. Open it holds the campaign rows, the car for an
 *    outcome without a list, the manufacturer-check widget, or the "run the check" action; it shuts while a lookup is in flight — with the outgoing content still inside it, so
 *    that content leaves with it — and opens again on the new content once the lookup has settled.
 *
 * What the panel may assert is decided by `panelVerdict` — see the invariant there. The rows are
 * a CSS grid with subgrid so the headings in the lead strip and the cells in the body share one
 * set of column tracks: columns take what their content needs, the description absorbs the slack.
 * Below the container breakpoint each row becomes a labelled card and the strip a single label.
 */
export const SscCampaigns: FunctionalComponent<Props> = (props, children) => {
  const { locale, loading, checking, retainedBody, onRunLookup, showTrace, openTraceKey, traces, traceError, onToggleTrace, customerMode } = props;

  const verdict = panelVerdict(props);
  const body = panelBody(props);
  const busy = loading || checking;
  const lead = panelLead(props, busy);
  const notice = leadNotice(props);

  // The body shuts while a lookup is in flight and whenever there is nothing to show; while shut
  // it keeps rendering what it last held, so that content slides away rather than blinking out.
  const bodyOpen = !loading && body !== 'none';
  const shown: BodyKind = body === 'none' ? retainedBody : body;
  // The table exists only while its rows are open: the grid, the heading row and its cells carry roles then and not before.
  const roles = shown === 'rows' && bodyOpen;

  const items = props.vehicleLoaded && props.authorized !== false ? campaignsOf(props.campaigns, customerMode) : [];
  const openDrawer = openDrawerKey(props);
  // The manufacturer's "pending" names no campaign, so it gets its own wording of the same next step.
  const manufacturerPending = props.authorized === false && props.checkStatus === 'recallExists';
  const actionOpen = !loading && ((bodyOpen && body === 'rows') || manufacturerPending);

  return (
    <section class="ssc-card" data-verdict={verdict.state} data-phase={busy ? 'busy' : 'settled'}>
      <header class="ssc-head lookup-head-band">
        <span class="ssc-title lookup-head-content">{locale.title}</span>
        <div class="ssc-summary lookup-head-content">
          <StatusBadge state={verdict.state} text={verdict.text} />
        </div>
        <LookupHeadWait />
      </header>

      {/* lookup-slide: the region under the head that travels on a composite's tab switch, clipped so it passes under the head, never over it. */}
      <div class="lookup-slide-clip">
        <div
          class={{ 'ssc-grid': true, 'lookup-slide': true, 'has-trace': showTrace, 'is-customer': customerMode }}
          data-note-only={customerMode && manufacturerPending && !loading ? 'true' : 'false'}
          role={roles ? 'table' : null}
        >
          <div class="ssc-lead layer-stack" data-lead={lead}>
            <div
              class={{ 'layer': true, 'ssc-lead-notice': true, [`is-${notice?.tone ?? 'none'}`]: !!notice }}
              data-active={lead === 'notice' ? 'true' : 'false'}
              role="status"
              aria-hidden={lead === 'notice' ? null : 'true'}
            >
              {notice && <Glyph kind={TONE_GLYPH[notice.tone]} className="notice-icon" />}
              <span>{notice?.text ?? ''}</span>
            </div>

            {/*
              Accessibility of the headings (F1). They are on screen idle and in flight too, but then there
              is no table, so the table roles are on only with open rows (the rule the grid and the body
              already follow) and the layer is aria-hidden without them: bare "Code Description Status"
              names a structure that is not there, and an outcome is announced by the notice's
              role="status". The headings are for the eye until the rows open.
            */}
            <div
              class="layer ssc-lead-columns"
              data-active={lead === 'columns' ? 'true' : 'false'}
              role={roles ? 'row' : null}
              aria-hidden={lead === 'columns' && roles ? null : 'true'}
            >
              <span class="ssc-cell ssc-code" role={roles ? 'columnheader' : null}>
                {locale.code}
              </span>
              <span class="ssc-cell ssc-description" role={roles ? 'columnheader' : null}>
                {locale.description}
              </span>
              <span class="ssc-cell ssc-status" role={roles ? 'columnheader' : null}>
                {locale.status}
              </span>
              {!customerMode && (
                <span class="ssc-cell ssc-labors" role={roles ? 'columnheader' : null}>
                  {locale.laborCodes}
                </span>
              )}
              {!customerMode && (
                <span class="ssc-cell ssc-parts" role={roles ? 'columnheader' : null}>
                  {locale.parts}
                </span>
              )}
              {showTrace && (
                <span class="ssc-cell ssc-trace-cell" role={roles ? 'columnheader' : null}>
                  <span class="sr-only">{locale.viewTrace}</span>
                </span>
              )}
              {/* Narrow panels drop the headings (each card labels its own fields) and keep one word on the strip. */}
              <span class="ssc-columns-label" aria-hidden="true">
                {locale.campaignList}
              </span>
            </div>
          </div>

          <div class="ssc-body collapsible" data-open={bodyOpen ? 'true' : 'false'} data-body={shown} role={roles ? 'rowgroup' : null} aria-hidden={bodyOpen ? null : 'true'}>
            <div class="collapsible-body ssc-body-inner">
              {shown === 'rows' && (
                <div class="ssc-rows">
                  {items.map((item, index) => {
                    const key = sscTraceKey(item, index);
                    const wanted = showTrace && openTraceKey === key;
                    const trace = traces[key] || item.trace;
                    // Fetching the evidence spins the button; the drawer opens only once there is
                    // something to show (openDrawerKey), so it never swaps a spinner for content mid-air.
                    const drawerOpen = openDrawer === key;
                    const fetching = wanted && !drawerOpen;

                    return [
                      <div class="ssc-row" role="row" data-open={drawerOpen ? 'true' : 'false'} data-trace-key={key} key={key}>
                        <div class="ssc-cell ssc-code" role="cell" data-label={locale.code}>
                          <strong>{item.sscCode}</strong>
                        </div>
                        <div class="ssc-cell ssc-description" role="cell" data-label={locale.description}>
                          {item.description}
                        </div>
                        <div class="ssc-cell ssc-status" role="cell" data-label={locale.status}>
                          <RepairStatus item={item} locale={locale} />
                        </div>
                        {!customerMode && (
                          <div class="ssc-cell ssc-labors" role="cell" data-label={locale.laborCodes}>
                            <div class="ssc-chips">
                              {(item.labors || []).length ? (item.labors || []).map(labor => <Chip tone="accent" text={labor?.laborCode} />) : <span class="ssc-none">—</span>}
                            </div>
                          </div>
                        )}
                        {!customerMode && (
                          <div class="ssc-cell ssc-parts" role="cell" data-label={locale.parts}>
                            <div class="ssc-chips">
                              {(item.parts || []).length ? (
                                (item.parts || []).map(part => <PartChip partNumber={part?.partNumber} isAvailable={part?.isAvailable} locale={locale} />)
                              ) : (
                                <span class="ssc-none">—</span>
                              )}
                            </div>
                          </div>
                        )}
                        {showTrace && (
                          <div class="ssc-cell ssc-trace-cell" role="cell">
                            <button
                              type="button"
                              class="ssc-trace-button"
                              data-loading={fetching ? 'true' : 'false'}
                              aria-busy={fetching ? 'true' : null}
                              aria-expanded={drawerOpen ? 'true' : 'false'}
                              title={drawerOpen ? locale.hideTrace : locale.viewTrace}
                              aria-label={drawerOpen ? locale.hideTrace : locale.viewTrace}
                              onClick={() => onToggleTrace(key)}
                            >
                              <Glyph kind="question" className="ssc-trace-button-icon" />
                              <span class="ssc-trace-button-spinner" aria-hidden="true" />
                            </button>
                          </div>
                        )}
                      </div>,
                      showTrace && (
                        <div class="ssc-trace-row" role="row" data-open={drawerOpen ? 'true' : 'false'} key={`${key}-trace`}>
                          <div role="cell">
                            <Collapsible open={drawerOpen}>
                              {/* Kept while the drawer shuts, so the evidence slides away rather than vanishing. */}
                              {(wanted || trace || traceError) && <SscTrace locale={locale} item={item} trace={trace} error={traceError} />}
                            </Collapsible>
                          </div>
                        </div>
                      ),
                    ];
                  })}
                </div>
              )}

              {shown === 'clear' && <LookupArt tone="positive" />}

              {shown === 'error' && <LookupArt tone="negative" failed />}

              {/* The answer cross-fades in over the widget in the open body, so neither pops. */}
              {(shown === 'check' || shown === 'answer') && (
                <div class="ssc-check-stack layer-stack">
                  <div class="layer ssc-check" data-active={shown === 'check' ? 'true' : 'false'} data-checking={checking ? 'true' : 'false'}>
                    {children}
                    <Collapsible open={checking} className="ssc-checking-slot">
                      <div class="ssc-checking" role="status">
                        <span class="ssc-spinner" aria-hidden="true" />
                        <span>{locale.checkingTMC}</span>
                      </div>
                    </Collapsible>
                  </div>
                  <div class="layer ssc-answer" data-active={shown === 'answer' ? 'true' : 'false'}>
                    {/* A pending answer asks for a service visit, not an alarm: the calm blue of the note under it, with a wrench. */}
                    {props.checkStatus && <LookupArt tone={ANSWER_TONE[props.checkStatus]} service={props.checkStatus === 'recallExists'} />}
                  </div>
                </div>
              )}

              {shown === 'run' && (
                <div class="ssc-run">
                  <button type="button" class="ssc-run-button" onClick={onRunLookup}>
                    <svg class="ssc-run-icon" viewBox="0 0 24 24" aria-hidden="true" focusable="false">
                      <circle cx="10.5" cy="10.5" r="6.5" fill="currentColor" fill-opacity="0.24" stroke="currentColor" stroke-width="1.6" />
                      <path d="M15.6 15.6L20.5 20.5" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" />
                    </svg>
                    <span>{locale.runCheck}</span>
                  </button>
                </div>
              )}
            </div>
          </div>

          {/* A customer reading campaign codes is told what to do; it slides with the rows. */}
          {customerMode && (
            <div class="ssc-action-slot collapsible" data-open={actionOpen ? 'true' : 'false'} role={roles ? 'row' : null} aria-hidden={actionOpen ? null : 'true'}>
              <div class="collapsible-body">
                <div class="ssc-action" role={roles ? 'cell' : null}>
                  <InfoIcon class="ssc-action-icon" />
                  <div>
                    <strong class="ssc-action-title">{locale.customerActionTitle}</strong>
                    <p class="ssc-action-text">{manufacturerPending ? locale.customerActionManufacturer : locale.customerAction}</p>
                  </div>
                </div>
              </div>
            </div>
          )}
        </div>
      </div>
    </section>
  );
};
