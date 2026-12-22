import type { EphemeralComponentParameterPreviewApiModel } from '../apis/dorc-api';

export const DEFAULT_EPHEMERAL_TIER = 'ephemeral';
export const DEFAULT_TTL_MINUTES = 240;
export const DEFAULT_MAX_TTL_MINUTES = 1440;

export interface TtlPreset {
  label: string;
  minutes: number;
}

export const WIZARD_TTL_PRESETS: readonly TtlPreset[] = [
  { label: '1h', minutes: 60 },
  { label: '2h', minutes: 120 },
  { label: '4h', minutes: 240 },
  { label: '8h', minutes: 480 },
  { label: '24h', minutes: 1440 }
];

export const EXTEND_TTL_PRESETS: readonly TtlPreset[] = [
  { label: '+30m', minutes: 30 },
  { label: '+1h', minutes: 60 },
  { label: '+2h', minutes: 120 },
  { label: '+4h', minutes: 240 }
];

export interface BlueprintMatrixTier {
  key: string;
  label: string;
}

export const BLUEPRINT_MATRIX_TIERS: readonly BlueprintMatrixTier[] = [
  { key: 'ephemeral', label: 'Ephemeral (PR)' },
  { key: 'xx', label: 'Temporary (xx)' },
  { key: 'dv', label: 'Dev (dv)' },
  { key: 'in', label: 'Integration (in)' },
  { key: 'qa', label: 'QA (qa)' },
  { key: 'ut', label: 'UAT (ut)' },
  { key: 'pp', label: 'Pre-Prod (pp)' },
  { key: 'ff', label: 'Fix-on-Fail (ff)' }
];

export const BLUEPRINT_TIER_KEYS: string[] = BLUEPRINT_MATRIX_TIERS.map(
  t => t.key
);

export type TierStrategyType = 'shared' | 'dedicated' | 'preprod';

export interface TierProfileBadgeMeta {
  code: string;
  label: string;
  isolationSummary: string;
}

export const TIER_PROFILES_META: Record<string, TierProfileBadgeMeta> = {
  ephemeral: {
    code: 'ephemeral',
    label: 'Ephemeral PR',
    isolationSummary:
      'Shared Host Services (create_service = false, shared Aiven PG/CH, traveler-unstable-dev Kafka 1p/1h, 400 RU/s / Basic SKU)'
  },
  xx: {
    code: 'xx',
    label: 'Temporary Use (xx)',
    isolationSummary:
      'Shared Host Services (create_service = false, shared Aiven PG/CH, traveler-unstable-dev Kafka 1p/1h, 400 RU/s / Basic SKU)'
  },
  dv: {
    code: 'dv',
    label: 'Dev (dv)',
    isolationSummary:
      'Shared Host Services (create_service = false, shared Aiven PG/CH, traveler-unstable-dev Kafka 1p/1h, 400 RU/s / Basic SKU)'
  },
  qa: {
    code: 'qa',
    label: 'QA (qa)',
    isolationSummary:
      'Dedicated Non-Prod Services (create_service = true, startup-4, traveler-non-prod Kafka 3p/24h, 1000 RU/s / Standard SKU)'
  },
  it: {
    code: 'it',
    label: 'Integration (it)',
    isolationSummary:
      'Dedicated Non-Prod Services (create_service = true, startup-4, traveler-non-prod Kafka 3p/24h, 1000 RU/s / Standard SKU)'
  },
  in: {
    code: 'in',
    label: 'Integration (in)',
    isolationSummary:
      'Dedicated Non-Prod Services (create_service = true, startup-4, traveler-non-prod Kafka 3p/24h, 1000 RU/s / Standard SKU)'
  },
  np: {
    code: 'np',
    label: 'Non-Prod (np)',
    isolationSummary:
      'Dedicated Non-Prod Services (create_service = true, startup-4, traveler-non-prod Kafka 3p/24h, 1000 RU/s / Standard SKU)'
  },
  ut: {
    code: 'ut',
    label: 'UAT (ut)',
    isolationSummary:
      'Dedicated Non-Prod Services (create_service = true, startup-16, traveler-non-prod Kafka 3p/24h, 1000 RU/s / Standard SKU)'
  },
  pp: {
    code: 'pp',
    label: 'Pre-Prod (pp)',
    isolationSummary:
      'Pre-Prod Dedicated Sizing (create_service = true, isolated RG, business-8/16, traveler-non-prod Kafka 6p/7d, 4000 RU/s / Premium SKU)'
  },
  ff: {
    code: 'ff',
    label: 'Fix-on-Fail (ff)',
    isolationSummary:
      'Fix-on-Fail Dedicated Sizing (create_service = true, isolated RG, business-8/16, traveler-non-prod Kafka 6p/7d, 4000 RU/s / Premium SKU)'
  }
};

export interface WizardTierCardInfo {
  tier: string;
  title: string;
  strategyBadge: string;
  strategyType: TierStrategyType;
  summary: string;
  specs: string[];
}

export const WIZARD_TIER_CARDS: WizardTierCardInfo[] = [
  {
    tier: 'ephemeral',
    title: 'Ephemeral PR (ephemeral)',
    strategyBadge: 'Shared Host Services',
    strategyType: 'shared',
    summary:
      'Fastest spin-up (~30s). Reuses shared non-prod host clusters with isolated schemas, topics, and databases (2-char code xx).',
    specs: [
      'create_service = false (shared Aiven PG/CH)',
      'traveler-unstable-dev Kafka (1 partition / 1h retention)',
      '400 RU/s Cosmos / Basic SKU'
    ]
  },
  {
    tier: 'xx',
    title: 'Temporary Use (xx)',
    strategyBadge: 'Shared Host Services',
    strategyType: 'shared',
    summary:
      'SEFE Standard v1.1 temporary / sandbox PoC tier backed by shared host services and timeboxed resources.',
    specs: [
      'create_service = false (shared Aiven PG/CH)',
      'traveler-unstable-dev Kafka (1 partition / 1h retention)',
      '400 RU/s Cosmos / Basic SKU'
    ]
  },
  {
    tier: 'dv',
    title: 'Dev (dv)',
    strategyBadge: 'Shared Host Services',
    strategyType: 'shared',
    summary:
      'Development integration tier backed by shared host services and lightweight topic/database isolation.',
    specs: [
      'create_service = false (shared Aiven PG/CH)',
      'traveler-unstable-dev Kafka (1 partition / 1h retention)',
      '400 RU/s Cosmos / Basic SKU'
    ]
  },
  {
    tier: 'qa',
    title: 'QA (qa)',
    strategyBadge: 'Dedicated Non-Prod Services',
    strategyType: 'dedicated',
    summary:
      'Dedicated non-production databases and multi-partition messaging for functional and QA testing.',
    specs: [
      'create_service = true (Aiven startup-4)',
      'traveler-non-prod Kafka (3 partitions / 24h retention)',
      '1000 RU/s Cosmos / Standard SKU'
    ]
  },
  {
    tier: 'it',
    title: 'Integration (it / in)',
    strategyBadge: 'Dedicated Non-Prod Services',
    strategyType: 'dedicated',
    summary:
      'Dedicated non-production services and multi-partition messaging for cross-system integration environments.',
    specs: [
      'create_service = true (Aiven startup-4)',
      'traveler-non-prod Kafka (3 partitions / 24h retention)',
      '1000 RU/s Cosmos / Standard SKU'
    ]
  },
  {
    tier: 'np',
    title: 'Non-Prod (np)',
    strategyBadge: 'Dedicated Non-Prod Services',
    strategyType: 'dedicated',
    summary:
      'Combined SEFE non-production tier for services sharing a unified non-prod environment footprint.',
    specs: [
      'create_service = true (Aiven startup-4)',
      'traveler-non-prod Kafka (3 partitions / 24h retention)',
      '1000 RU/s Cosmos / Standard SKU'
    ]
  },
  {
    tier: 'ut',
    title: 'UAT (ut)',
    strategyBadge: 'Dedicated Non-Prod Services',
    strategyType: 'dedicated',
    summary:
      'Dedicated higher-memory non-prod instances for user acceptance and pre-release verification.',
    specs: [
      'create_service = true (Aiven startup-16)',
      'traveler-non-prod Kafka (3 partitions / 24h retention)',
      '1000 RU/s Cosmos / Standard SKU'
    ]
  },
  {
    tier: 'pp',
    title: 'Pre-Prod (pp)',
    strategyBadge: 'Pre-Prod Dedicated Sizing',
    strategyType: 'preprod',
    summary:
      'Pre-production sizing with isolated resource group, dedicated services, and production-like throughput for pre-release validation.',
    specs: [
      'create_service = true (business-8 / business-16)',
      'traveler-non-prod Kafka (6 partitions / 7d retention)',
      '4000 RU/s Cosmos / Premium SKU'
    ]
  },
  {
    tier: 'ff',
    title: 'Fix-on-Fail (ff)',
    strategyBadge: 'Pre-Prod Dedicated Sizing',
    strategyType: 'preprod',
    summary:
      'Production-mirrored non-prod sizing with isolated resource group and dedicated services for fix-on-fail reproduction and hotfix verification.',
    specs: [
      'create_service = true (business-8 / business-16)',
      'traveler-non-prod Kafka (6 partitions / 7d retention)',
      '4000 RU/s Cosmos / Premium SKU'
    ]
  }
];

export function getTierProfileMeta(tierCode: string): TierProfileBadgeMeta {
  const normalized = tierCode.toLowerCase();
  return (
    TIER_PROFILES_META[normalized] || {
      code: normalized,
      label: normalized.toUpperCase(),
      isolationSummary: `Tier: ${normalized}`
    }
  );
}

export function getTierStrategyClass(tierCode: string): string {
  const normalized = tierCode.toLowerCase();
  if (
    normalized === 'ephemeral' ||
    normalized === 'xx' ||
    normalized === 'dv'
  ) {
    return 'tier-shared';
  }
  if (
    normalized === 'qa' ||
    normalized === 'it' ||
    normalized === 'in' ||
    normalized === 'np' ||
    normalized === 'ut'
  ) {
    return 'tier-dedicated';
  }
  if (normalized === 'pp' || normalized === 'ff') {
    return 'tier-preprod';
  }
  return '';
}

export function isTransitionalEphemeralState(stateValue: string): boolean {
  const normalized = stateValue.toLowerCase();
  return (
    normalized === 'provisioning' ||
    normalized === 'testing' ||
    normalized === 'tearingdown'
  );
}

export function isFailedEphemeralState(stateValue: string): boolean {
  const normalized = stateValue.toLowerCase();
  return (
    normalized === 'teardownfailed' ||
    normalized === 'provisionfailed' ||
    normalized === 'validationfailed'
  );
}

export function getEphemeralStateBadgeClass(stateValue: string): string {
  const normalized = stateValue.toLowerCase();
  switch (normalized) {
    case 'provisioning':
      return 'pill-state-provisioning';
    case 'ready':
      return 'pill-state-ready';
    case 'testing':
      return 'pill-state-testing';
    case 'tearingdown':
      return 'pill-state-tearingdown';
    case 'torndown':
      return 'pill-state-torndown';
    case 'teardownfailed':
      return 'pill-state-teardownfailed';
    case 'provisionfailed':
      return 'pill-state-provisionfailed';
    case 'validationfailed':
      return 'pill-state-validationfailed';
    default:
      return 'pill-state-ready';
  }
}

export function parseUtcMs(
  dateValue: string | Date | null | undefined
): number | null {
  if (!dateValue) {
    return null;
  }
  if (dateValue instanceof Date) {
    const ms = dateValue.getTime();
    return Number.isNaN(ms) ? null : ms;
  }
  const trimmed = String(dateValue).trim();
  if (!trimmed) {
    return null;
  }
  const normalized =
    trimmed.endsWith('Z') || /[+-]\d{2}:\d{2}$/.test(trimmed)
      ? trimmed
      : `${trimmed}Z`;
  const parsed = Date.parse(normalized);
  return Number.isNaN(parsed) ? null : parsed;
}

export function formatRemainingDuration(diffMs: number): string {
  const totalSec = Math.floor(diffMs / 1000);
  const hours = Math.floor(totalSec / 3600);
  const minutes = Math.floor((totalSec % 3600) / 60);
  const seconds = totalSec % 60;
  return hours > 0
    ? `${hours}h ${minutes}m ${seconds}s`
    : `${minutes}m ${seconds}s`;
}

export function formatTtlSummary(
  defaultTtlMinutes?: number | null,
  maxTtlMinutes?: number | null
): string {
  const def = defaultTtlMinutes || DEFAULT_TTL_MINUTES;
  const max = maxTtlMinutes || DEFAULT_MAX_TTL_MINUTES;
  return `TTL: ${def}m (Max ${max}m)`;
}

export interface ParsedBlueprintOverrides {
  globalOverrides: Record<string, string>;
  tierOverrides: Record<string, Record<string, string>>;
  parseError?: string;
}

function isScalarOverrideValue(
  value: unknown
): value is string | number | boolean {
  return (
    typeof value === 'string' ||
    typeof value === 'number' ||
    typeof value === 'boolean'
  );
}

export function parseBlueprintOverridesJson(
  raw: string | null | undefined
): ParsedBlueprintOverrides {
  if (!raw || !raw.trim()) {
    return { globalOverrides: {}, tierOverrides: {} };
  }
  try {
    const parsed: unknown = JSON.parse(raw);
    if (typeof parsed !== 'object' || parsed === null || Array.isArray(parsed)) {
      return {
        globalOverrides: {},
        tierOverrides: {},
        parseError: 'TierParameterOverridesJson must be a JSON object.'
      };
    }
    const globalOverrides: Record<string, string> = {};
    const tierOverrides: Record<string, Record<string, string>> = {};
    for (const [key, value] of Object.entries(
      parsed as Record<string, unknown>
    )) {
      if (isScalarOverrideValue(value)) {
        globalOverrides[key] = String(value);
        continue;
      }
      if (value === null || Array.isArray(value) || typeof value !== 'object') {
        return {
          globalOverrides: {},
          tierOverrides: {},
          parseError: `TierParameterOverridesJson entry '${key}' must be a scalar value or a tier object.`
        };
      }
      const inner: Record<string, string> = {};
      for (const [k, v] of Object.entries(value as Record<string, unknown>)) {
        if (!isScalarOverrideValue(v)) {
          return {
            globalOverrides: {},
            tierOverrides: {},
            parseError: `TierParameterOverridesJson entry '${key}.${k}' must be a scalar string, number, or boolean.`
          };
        }
        inner[k] = String(v);
      }
      tierOverrides[key.toLowerCase()] = inner;
    }
    return { globalOverrides, tierOverrides };
  } catch (err) {
    const rawDetail = err instanceof Error ? err.message.replace(/\.+$/, '') : '';
    const detail = rawDetail ? `: ${rawDetail}` : '';
    return {
      globalOverrides: {},
      tierOverrides: {},
      parseError: `Malformed TierParameterOverridesJson${detail}.`
    };
  }
}

export function serializeBlueprintOverridesJson(
  globalOverrides: Record<string, string>,
  tierOverrides: Record<string, Record<string, string>>
): string {
  const cleaned: Record<string, string | Record<string, string>> = {};
  for (const [key, value] of Object.entries(globalOverrides)) {
    if (key.trim().length > 0 && value !== undefined) {
      cleaned[key] = value;
    }
  }
  for (const [tier, entries] of Object.entries(tierOverrides)) {
    const nonEmpty = Object.entries(entries).filter(
      ([k, v]) => k.trim().length > 0 && v !== undefined
    );
    if (nonEmpty.length > 0) {
      cleaned[tier] = Object.fromEntries(nonEmpty);
    }
  }
  return JSON.stringify(cleaned, null, 2);
}

export function countBlueprintOverrides(
  raw: string | null | undefined
): number {
  const { globalOverrides, tierOverrides } = parseBlueprintOverridesJson(raw);
  let total = Object.keys(globalOverrides).length;
  for (const entries of Object.values(tierOverrides)) {
    total += Object.keys(entries).length;
  }
  return total;
}

export interface ComponentIsolationInfo {
  isSharedService: boolean;
  isSharedResourceGroup: boolean;
  isIsolatedResourceGroup: boolean;
  label: string;
  badgeClass: 'badge-shared' | 'badge-shared-rg' | 'badge-dedicated';
  tooltip: string;
}

export function resolveComponentIsolation(
  comp: EphemeralComponentParameterPreviewApiModel
): ComponentIsolationInfo {
  const paramsObj = comp.ResolvedParameters || {};
  const createServiceVal = String(paramsObj['create_service'] ?? '')
    .trim()
    .toLowerCase();
  const createRgVal = String(paramsObj['create_resource_group'] ?? '')
    .trim()
    .toLowerCase();

  const isSharedService =
    Boolean(comp.IsSharedService) || createServiceVal === 'false';
  const isSharedResourceGroup = createRgVal === 'false';
  const isIsolatedResourceGroup = createRgVal === 'true';

  if (isSharedService && isSharedResourceGroup) {
    return {
      isSharedService,
      isSharedResourceGroup,
      isIsolatedResourceGroup,
      label: 'Shared Host Service (Shared RG)',
      badgeClass: 'badge-shared',
      tooltip:
        'Reuses shared host service (create_service = false) in a shared Azure resource group (create_resource_group = false)'
    };
  }

  if (isSharedService) {
    return {
      isSharedService,
      isSharedResourceGroup,
      isIsolatedResourceGroup,
      label: 'Shared Host Service',
      badgeClass: 'badge-shared',
      tooltip:
        'Reuses shared non-prod host service with isolated schema/topic/database'
    };
  }

  if (isSharedResourceGroup) {
    return {
      isSharedService,
      isSharedResourceGroup,
      isIsolatedResourceGroup,
      label: 'Dedicated Service (Shared RG)',
      badgeClass: 'badge-shared-rg',
      tooltip:
        'Dedicated service instance deployed into a shared Azure resource group (create_resource_group = false)'
    };
  }

  if (isIsolatedResourceGroup) {
    return {
      isSharedService,
      isSharedResourceGroup,
      isIsolatedResourceGroup,
      label: 'Dedicated Service (Isolated RG)',
      badgeClass: 'badge-dedicated',
      tooltip:
        'Dedicated service instance in an isolated Azure resource group (create_resource_group = true)'
    };
  }

  return {
    isSharedService,
    isSharedResourceGroup,
    isIsolatedResourceGroup,
    label: 'Dedicated Service',
    badgeClass: 'badge-dedicated',
    tooltip: 'Dedicated non-production service instance'
  };
}
