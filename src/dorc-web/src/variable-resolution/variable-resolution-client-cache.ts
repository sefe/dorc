import { PropertyValuesApi } from '../apis/dorc-api';
import type {
  PropertyResolutionPreviewRequestApiModel,
  PropertyResolutionTraceApiModel,
  RequestProperty
} from '../apis/dorc-api';
import { dorcApiConfiguration } from '../services/dorc-api-configuration';

export interface VariableResolutionContext {
  environmentName?: string;
  projectName?: string;
  requestOverrides?: RequestProperty[];
  locationKind?:
    | 'deploy-request'
    | 'script-arguments'
    | 'bundle-request'
    | 'deployment-definition'
    | 'ephemeral-wizard'
    | 'raw-json';
}

export type VariableResolutionTransport = (
  request: PropertyResolutionPreviewRequestApiModel,
  signal?: AbortSignal
) => Promise<PropertyResolutionTraceApiModel[]>;

interface CachedTraceEntry {
  trace: PropertyResolutionTraceApiModel;
  expiresAt: number;
}

interface PendingBatchBucket {
  context: VariableResolutionContext;
  generation: number;
  variableNames: Map<string, string>;
  resolvers: Array<{
    requestedNames: string[];
    preCached: Map<string, PropertyResolutionTraceApiModel>;
    resolve: (result: Map<string, PropertyResolutionTraceApiModel>) => void;
    reject: (reason: unknown) => void;
  }>;
  timerId: ReturnType<typeof setTimeout>;
}

const DEFAULT_TTL_MS = 30_000;
const DEFAULT_COALESCE_WINDOW_MS = 250;
const MAX_BATCH_VARIABLE_NAMES = 250;
const MAX_CACHED_CONTEXTS = 32;

function defaultTransport(
  request: PropertyResolutionPreviewRequestApiModel,
  signal?: AbortSignal
): Promise<PropertyResolutionTraceApiModel[]> {
  const api = new PropertyValuesApi(dorcApiConfiguration);
  return new Promise<PropertyResolutionTraceApiModel[]>((resolve, reject) => {
    if (signal?.aborted) {
      reject(new DOMException('Aborted', 'AbortError'));
      return;
    }

    let settled = false;
    const subscriptionRef: { unsubscribe?: () => void } = {};

    const onAbort = () => {
      if (settled) {
        return;
      }
      settled = true;
      subscriptionRef.unsubscribe?.();
      reject(new DOMException('Aborted', 'AbortError'));
    };

    const sub = api
      .apiPropertyValuesResolvePreviewPost({
        propertyResolutionPreviewRequestApiModel: request
      })
      .subscribe({
        next: val => {
          if (settled) {
            return;
          }
          settled = true;
          signal?.removeEventListener('abort', onAbort);
          resolve(val);
        },
        error: err => {
          if (settled) {
            return;
          }
          settled = true;
          signal?.removeEventListener('abort', onAbort);
          reject(err);
        }
      });

    subscriptionRef.unsubscribe = () => sub.unsubscribe();
    if (!settled) {
      signal?.addEventListener('abort', onAbort, { once: true });
    }
  });
}

export function sanitizeRequestOverridesForPreview(
  overrides?: RequestProperty[] | null
): RequestProperty[] | null {
  if (!overrides || overrides.length === 0) {
    return null;
  }
  return overrides.map(override => ({
    ...override,
    PropertyValue: override.IsSensitive ? '' : override.PropertyValue
  }));
}

function snapshotResolutionContext(
  context: VariableResolutionContext
): VariableResolutionContext {
  return {
    ...context,
    requestOverrides:
      sanitizeRequestOverridesForPreview(context.requestOverrides) ?? undefined
  };
}

export function computeResolutionContextKey(
  context: VariableResolutionContext
): string {
  const env = (context.environmentName ?? '').trim().toLowerCase();
  const proj = (context.projectName ?? '').trim().toLowerCase();
  const overrides = (context.requestOverrides ?? [])
    .filter(o => Boolean(o.PropertyName?.trim()))
    .map(o => ({
      name: o.PropertyName!.trim().toLowerCase(),
      val: o.IsSensitive ? '[REDACTED]' : (o.PropertyValue ?? ''),
      sec: Boolean(o.IsSensitive)
    }))
    .sort((a, b) => a.name.localeCompare(b.name));

  return JSON.stringify({ env, proj, overrides });
}

export class VariableResolutionClientCache {
  private readonly cache = new Map<string, Map<string, CachedTraceEntry>>();
  private readonly pendingBuckets = new Map<string, PendingBatchBucket>();
  private readonly inFlight = new Map<
    string,
    Map<string, Promise<PropertyResolutionTraceApiModel | undefined>>
  >();
  private readonly activeAbortControllers = new Set<AbortController>();
  private readonly transport: VariableResolutionTransport;
  private readonly ttlMs: number;
  private readonly coalesceWindowMs: number;
  private cacheGeneration = 0;

  constructor(options?: {
    transport?: VariableResolutionTransport;
    ttlMs?: number;
    coalesceWindowMs?: number;
  }) {
    this.transport = options?.transport ?? defaultTransport;
    this.ttlMs = options?.ttlMs ?? DEFAULT_TTL_MS;
    this.coalesceWindowMs =
      options?.coalesceWindowMs ?? DEFAULT_COALESCE_WINDOW_MS;
  }

  getGeneration(): number {
    return this.cacheGeneration;
  }

  clear(): void {
    this.cacheGeneration++;
    this.cache.clear();
    this.inFlight.clear();
    for (const bucket of this.pendingBuckets.values()) {
      clearTimeout(bucket.timerId);
      const abortErr = new DOMException('Cache cleared', 'AbortError');
      for (const waiter of bucket.resolvers) {
        waiter.reject(abortErr);
      }
    }
    this.pendingBuckets.clear();
    for (const controller of this.activeAbortControllers) {
      controller.abort();
    }
    this.activeAbortControllers.clear();
  }

  private evictExpiredEntries(now: number): void {
    for (const [ctxKey, ctxMap] of this.cache.entries()) {
      for (const [varName, entry] of ctxMap.entries()) {
        if (entry.expiresAt <= now) {
          ctxMap.delete(varName);
        }
      }
      if (ctxMap.size === 0) {
        this.cache.delete(ctxKey);
      }
    }
  }

  resolveVariables(
    context: VariableResolutionContext,
    variableNames: string[],
    signal?: AbortSignal
  ): Promise<Map<string, PropertyResolutionTraceApiModel>> {
    const cleanNames = Array.from(
      new Set(variableNames.map(n => n.trim()).filter(Boolean))
    );

    if (cleanNames.length === 0) {
      return Promise.resolve(new Map());
    }

    if (signal?.aborted) {
      return Promise.reject(new DOMException('Aborted', 'AbortError'));
    }

    const contextKey = computeResolutionContextKey(context);
    const now = Date.now();
    this.evictExpiredEntries(now);
    const contextCache = this.cache.get(contextKey);
    const contextInFlight = this.inFlight.get(contextKey);
    const missingNames: string[] = [];
    const preCached = new Map<string, PropertyResolutionTraceApiModel>();
    const awaitedInFlight: Array<{
      name: string;
      promise: Promise<PropertyResolutionTraceApiModel | undefined>;
    }> = [];

    for (const name of cleanNames) {
      const lower = name.toLowerCase();
      const hit = contextCache?.get(lower);
      if (hit) {
        preCached.set(name, hit.trace);
      } else if (contextInFlight?.has(lower)) {
        awaitedInFlight.push({ name, promise: contextInFlight.get(lower)! });
      } else {
        missingNames.push(name);
      }
    }

    if (missingNames.length === 0 && awaitedInFlight.length === 0) {
      return Promise.resolve(preCached);
    }

    const combineWithInFlight = async (
      fetched: Map<string, PropertyResolutionTraceApiModel>
    ): Promise<Map<string, PropertyResolutionTraceApiModel>> => {
      if (awaitedInFlight.length > 0) {
        const results = await Promise.all(
          awaitedInFlight.map(item => item.promise)
        );
        for (let i = 0; i < awaitedInFlight.length; i++) {
          const trace = results[i];
          if (trace) {
            fetched.set(awaitedInFlight[i].name, trace);
          }
        }
      }
      return fetched;
    };

    if (missingNames.length === 0) {
      return combineWithInFlight(preCached);
    }

    const bucketPromise = new Promise<
      Map<string, PropertyResolutionTraceApiModel>
    >((resolve, reject) => {
      if (signal) {
        signal.addEventListener(
          'abort',
          () => reject(new DOMException('Aborted', 'AbortError')),
          { once: true }
        );
      }

      let bucket = this.pendingBuckets.get(contextKey);
      if (!bucket) {
        const timerId = setTimeout(
          () => this.flushBucket(contextKey),
          this.coalesceWindowMs
        );
        bucket = {
          context: snapshotResolutionContext(context),
          generation: this.cacheGeneration,
          variableNames: new Map(),
          resolvers: [],
          timerId
        };
        this.pendingBuckets.set(contextKey, bucket);
      }

      for (const missing of missingNames) {
        const lower = missing.toLowerCase();
        if (!bucket.variableNames.has(lower)) {
          bucket.variableNames.set(lower, missing);
        }
      }

      bucket.resolvers.push({
        requestedNames: cleanNames,
        preCached,
        resolve,
        reject
      });
    });

    return bucketPromise.then(combineWithInFlight);
  }

  private async flushBucket(contextKey: string): Promise<void> {
    const bucket = this.pendingBuckets.get(contextKey);
    if (!bucket) {
      return;
    }
    this.pendingBuckets.delete(contextKey);

    const namesToFetch = Array.from(bucket.variableNames.values());
    const chunks: string[][] = [];
    for (let i = 0; i < namesToFetch.length; i += MAX_BATCH_VARIABLE_NAMES) {
      chunks.push(namesToFetch.slice(i, i + MAX_BATCH_VARIABLE_NAMES));
    }

    const controller = new AbortController();
    this.activeAbortControllers.add(controller);

    let inFlightMap = this.inFlight.get(contextKey);
    if (!inFlightMap) {
      inFlightMap = new Map();
      this.inFlight.set(contextKey, inFlightMap);
    }

    let resolveBatch!: (
      traces: Map<string, PropertyResolutionTraceApiModel>
    ) => void;
    let rejectBatch!: (err: unknown) => void;
    const batchPromise = new Promise<
      Map<string, PropertyResolutionTraceApiModel>
    >((res, rej) => {
      resolveBatch = res;
      rejectBatch = rej;
    });
    // Prevent unhandled rejection events if transport fails or clear() aborts
    // when no second concurrent caller awaits the derived inFlightMap entries.
    batchPromise.catch(() => undefined);

    for (const name of namesToFetch) {
      const lower = name.toLowerCase();
      const entryPromise = batchPromise.then(map => map.get(lower));
      entryPromise.catch(() => undefined);
      inFlightMap.set(lower, entryPromise);
    }

    try {
      const sanitizedOverrides = sanitizeRequestOverridesForPreview(
        bucket.context.requestOverrides
      );
      const chunkResults = await Promise.all(
        chunks.map(chunk =>
          this.transport(
            {
              EnvironmentName: bucket.context.environmentName ?? null,
              PropertyNames: chunk,
              RequestOverrides: sanitizedOverrides
            },
            controller.signal
          )
        )
      );

      const expiresAt = Date.now() + this.ttlMs;
      let contextCache = this.cache.get(contextKey);
      const transientTraces = new Map<
        string,
        PropertyResolutionTraceApiModel
      >();

      for (const traces of chunkResults) {
        for (const trace of traces) {
          if (trace.PropertyName) {
            const varKey = trace.PropertyName.toLowerCase();
            transientTraces.set(varKey, trace);
            if (bucket.generation === this.cacheGeneration) {
              // B4: cache redacted secure results too (server always redacts secrets)
              if (!contextCache) {
                if (this.cache.size >= MAX_CACHED_CONTEXTS) {
                  const oldestKey = this.cache.keys().next().value!;
                  this.cache.delete(oldestKey);
                }
                contextCache = new Map();
                this.cache.set(contextKey, contextCache);
              }
              contextCache.set(varKey, {
                trace,
                expiresAt
              });
            }
          }
        }
      }

      resolveBatch(transientTraces);

      for (const waiter of bucket.resolvers) {
        const out = new Map<string, PropertyResolutionTraceApiModel>();
        for (const name of waiter.requestedNames) {
          const lower = name.toLowerCase();
          const result =
            waiter.preCached.get(name) ??
            transientTraces.get(lower) ??
            contextCache?.get(lower)?.trace;
          if (result) {
            out.set(name, result);
          }
        }
        waiter.resolve(out);
      }
    } catch (err) {
      rejectBatch(err);
      for (const waiter of bucket.resolvers) {
        waiter.reject(err);
      }
    } finally {
      this.activeAbortControllers.delete(controller);
      const currentInFlight = this.inFlight.get(contextKey);
      if (currentInFlight === inFlightMap) {
        for (const name of namesToFetch) {
          currentInFlight.delete(name.toLowerCase());
        }
        if (currentInFlight.size === 0) {
          this.inFlight.delete(contextKey);
        }
      }
    }
  }
}

export const defaultVariableResolutionClientCache =
  new VariableResolutionClientCache();
