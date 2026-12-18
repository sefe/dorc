import type { ReactiveController, ReactiveControllerHost } from 'lit';

export interface DollarTokenSpan {
  start: number;
  end: number;
  query: string;
}

export interface DollarTokenAutocompleteItem {
  name: string;
  description?: string;
  category?: string;
  isCollision?: boolean;
  collisionDiagnostic?: string;
}

const IDENTIFIER_CHAR_PATTERN = /^[A-Za-z0-9_.&-]$/;

/**
 * Finds the active `$Identifier` token span surrounding the caret.
 * Requires at least one identifier character after `$` (S1) so bare `$` does
 * not open the popup. Replaces the entire token span around the caret
 * (including any existing trailing chars or closing `$`).
 */
export function findDollarTokenSpanAtCaret(
  value: string,
  caretPosition: number
): DollarTokenSpan | null {
  const clampedCaret = Math.max(0, Math.min(caretPosition, value.length));
  if (clampedCaret === 0) {
    return null;
  }

  // Walk backward from caret to find the opening `$`
  let openIdx = -1;
  for (let i = clampedCaret - 1; i >= 0; i--) {
    const ch = value[i];
    if (ch === '$') {
      // Ignore escaped `$$`
      if (i > 0 && value[i - 1] === '$') {
        return null;
      }
      openIdx = i;
      break;
    }
    if (!IDENTIFIER_CHAR_PATTERN.test(ch)) {
      return null;
    }
  }

  if (openIdx < 0) {
    return null;
  }

  // Require at least one identifier character immediately after `$`
  const afterOpen = openIdx + 1;
  if (
    afterOpen >= value.length ||
    !IDENTIFIER_CHAR_PATTERN.test(value[afterOpen])
  ) {
    return null;
  }

  // Walk forward from caret to capture the full token span (and optional closing `$`)
  let endIdx = clampedCaret;
  while (endIdx < value.length && IDENTIFIER_CHAR_PATTERN.test(value[endIdx])) {
    endIdx++;
  }
  const hasClosingDollar = endIdx < value.length && value[endIdx] === '$';
  const spanEnd = hasClosingDollar ? endIdx + 1 : endIdx;

  // Query is the text typed between `$` and caret
  const query = value.slice(afterOpen, clampedCaret);
  if (query.length === 0) {
    return null;
  }

  return {
    start: openIdx,
    end: spanEnd,
    query
  };
}

export function replaceDollarTokenSpan(
  value: string,
  span: DollarTokenSpan,
  selectedVariableName: string
): { nextValue: string; nextCaret: number } {
  const inserted = `$${selectedVariableName}$`;
  const nextValue =
    value.slice(0, span.start) + inserted + value.slice(span.end);
  return {
    nextValue,
    nextCaret: span.start + inserted.length
  };
}

export class DollarTokenAutocompleteController implements ReactiveController {
  private readonly host: ReactiveControllerHost;
  private candidates: DollarTokenAutocompleteItem[] = [];
  private maxSuggestions: number;

  public open = false;
  public activeIndex = -1;
  public suggestions: DollarTokenAutocompleteItem[] = [];
  public activeSpan: DollarTokenSpan | null = null;
  public readonly listboxId: string;

  constructor(
    host: ReactiveControllerHost,
    options?: { maxSuggestions?: number; listboxId?: string }
  ) {
    this.host = host;
    this.maxSuggestions = options?.maxSuggestions ?? 12;
    this.listboxId =
      options?.listboxId ??
      `dollar-token-listbox-${Math.random().toString(36).slice(2, 9)}`;
    host.addController(this);
  }

  hostConnected(): void {
    // Lifecycle hook required by ReactiveController
  }

  hostDisconnected(): void {
    this.close();
  }

  setCandidates(candidates: DollarTokenAutocompleteItem[]): void {
    this.candidates = candidates;
  }

  updateFromInput(value: string, caretPosition: number): void {
    const span = findDollarTokenSpanAtCaret(value, caretPosition);
    if (!span) {
      this.close();
      return;
    }

    const q = span.query.toLowerCase();
    const matched = this.candidates
      .filter(item => item.name.toLowerCase().includes(q))
      .sort((a, b) => {
        const aStarts = a.name.toLowerCase().startsWith(q) ? 0 : 1;
        const bStarts = b.name.toLowerCase().startsWith(q) ? 0 : 1;
        if (aStarts !== bStarts) return aStarts - bStarts;
        return a.name.localeCompare(b.name);
      })
      .slice(0, this.maxSuggestions);

    if (matched.length === 0) {
      this.close();
      return;
    }

    this.activeSpan = span;
    this.suggestions = matched;
    this.open = true;
    // S1: Do NOT auto-select an item on open; require explicit user navigation
    this.activeIndex = -1;
    this.host.requestUpdate();
  }

  close(): void {
    if (
      !this.open &&
      this.activeIndex === -1 &&
      this.suggestions.length === 0
    ) {
      return;
    }
    this.open = false;
    this.activeIndex = -1;
    this.suggestions = [];
    this.activeSpan = null;
    this.host.requestUpdate();
  }

  get activeOptionId(): string | undefined {
    if (
      !this.open ||
      this.activeIndex < 0 ||
      this.activeIndex >= this.suggestions.length
    ) {
      return undefined;
    }
    return `${this.listboxId}-opt-${this.activeIndex}`;
  }

  /**
   * Handles keyboard navigation for ARIA combobox autocomplete (S1):
   * - ArrowDown / ArrowUp move explicit selection
   * - Enter accepts ONLY when an item is explicitly selected (activeIndex >= 0)
   * - Tab closes the popup and lets focus move naturally out of the field
   * - Escape closes the popup
   */
  handleKeyDown(
    event: KeyboardEvent,
    currentValue: string,
    onAccept: (
      nextValue: string,
      nextCaret: number,
      item: DollarTokenAutocompleteItem
    ) => void
  ): boolean {
    if (!this.open) {
      return false;
    }

    if (event.key === 'ArrowDown') {
      event.preventDefault();
      this.activeIndex =
        this.activeIndex < this.suggestions.length - 1
          ? this.activeIndex + 1
          : 0;
      this.host.requestUpdate();
      return true;
    }

    if (event.key === 'ArrowUp') {
      event.preventDefault();
      this.activeIndex =
        this.activeIndex > 0
          ? this.activeIndex - 1
          : this.suggestions.length - 1;
      this.host.requestUpdate();
      return true;
    }

    if (event.key === 'Escape') {
      event.preventDefault();
      this.close();
      return true;
    }

    if (event.key === 'Tab') {
      // S1: Tab must leave the field without accepting
      this.close();
      return false;
    }

    if (event.key === 'Enter') {
      if (
        this.activeIndex >= 0 &&
        this.activeIndex < this.suggestions.length &&
        this.activeSpan
      ) {
        event.preventDefault();
        const item = this.suggestions[this.activeIndex];
        const { nextValue, nextCaret } = replaceDollarTokenSpan(
          currentValue,
          this.activeSpan,
          item.name
        );
        this.close();
        onAccept(nextValue, nextCaret, item);
        return true;
      }
      return false;
    }

    return false;
  }

  selectAt(
    index: number,
    currentValue: string,
    onAccept: (
      nextValue: string,
      nextCaret: number,
      item: DollarTokenAutocompleteItem
    ) => void
  ): boolean {
    if (
      !this.open ||
      !this.activeSpan ||
      index < 0 ||
      index >= this.suggestions.length
    ) {
      return false;
    }
    const item = this.suggestions[index];
    const { nextValue, nextCaret } = replaceDollarTokenSpan(
      currentValue,
      this.activeSpan,
      item.name
    );
    this.close();
    onAccept(nextValue, nextCaret, item);
    return true;
  }
}
