export interface ArgumentGridRow {
  key: string;
  value: string;
  /** Preserves any extra keys on multi-key objects or non-standard entries (S4). */
  extraEntries?: Record<string, unknown>;
  /** True when the original array element was not a single-key string-valued object. */
  rawEntry?: unknown;
}

/**
 * Lossless model for script argument arrays (`Array<Record<string, unknown>>`),
 * ensuring unknown or multi-key argument entries are preserved across edits (S4).
 */
export class ArgumentGridModel {
  private rows: ArgumentGridRow[] = [];

  constructor(initialArguments?: unknown[]) {
    if (Array.isArray(initialArguments)) {
      this.load(initialArguments);
    }
  }

  load(items: unknown[]): void {
    this.rows = items.map(item => {
      if (item !== null && typeof item === 'object' && !Array.isArray(item)) {
        const entries = Object.entries(item as Record<string, unknown>);
        if (entries.length === 0) {
          return { key: '', value: '', rawEntry: item };
        }
        const [firstKey, firstValue] = entries[0];
        const extraEntries: Record<string, unknown> = {};
        for (let i = 1; i < entries.length; i++) {
          extraEntries[entries[i][0]] = entries[i][1];
        }
        const displayValue =
          firstValue === null || firstValue === undefined
            ? ''
            : typeof firstValue === 'object'
              ? JSON.stringify(firstValue)
              : String(firstValue);
        return {
          key: firstKey,
          value: displayValue,
          extraEntries: Object.keys(extraEntries).length > 0 ? extraEntries : undefined,
          rawEntry: item
        };
      }
      return {
        key: '',
        value: item === null || item === undefined ? '' : String(item),
        rawEntry: item
      };
    });
  }

  getRows(): ArgumentGridRow[] {
    return this.rows.map(r => ({
      ...r,
      extraEntries: r.extraEntries ? { ...r.extraEntries } : undefined
    }));
  }

  setRow(index: number, key: string, value: string): void {
    if (index < 0 || index >= this.rows.length) return;
    const existing = this.rows[index];
    if (key === existing.key && value === existing.value) {
      return;
    }
    this.rows[index] = {
      key,
      value,
      extraEntries: existing.extraEntries
    };
  }

  addRow(key = '', value = ''): void {
    this.rows.push({ key, value });
  }

  removeRow(index: number): void {
    if (index < 0 || index >= this.rows.length) return;
    this.rows.splice(index, 1);
  }

  toJsonArray(): unknown[] {
    return this.rows
      .filter(row => row.rawEntry !== undefined || row.key.trim().length > 0 || row.value.length > 0)
      .map(row => {
        if (row.rawEntry !== undefined) {
          return row.rawEntry;
        }
        const obj: Record<string, unknown> = {
          [row.key]: row.value
        };
        if (row.extraEntries) {
          for (const [k, v] of Object.entries(row.extraEntries)) {
            if (
              k !== '__proto__' &&
              !Object.prototype.hasOwnProperty.call(obj, k)
            ) {
              obj[k] = v;
            }
          }
        }
        return obj;
      });
  }
}
