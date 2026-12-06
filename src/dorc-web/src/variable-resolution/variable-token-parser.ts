export type ParsedVariableToken =
  | { kind: 'static'; value: string; rawText: string }
  | {
      kind: 'variable';
      variableName: string;
      rawText: string;
      syntax: 'dollar' | 'brace';
    }
  | { kind: 'escaped-dollar'; value: '$'; rawText: '$$' }
  | { kind: 'expression-prefix'; rawText: 'fn:'; expressionBody: string }
  | { kind: 'unclosed-token'; rawText: string };

export type VariableTokenSyntaxLocationKind =
  | 'deploy-request'
  | 'script-arguments'
  | 'bundle-request'
  | 'deployment-definition'
  | 'ephemeral-wizard'
  | 'raw-json';

export type VariableTokenSyntaxProfile = 'standard' | 'brace-only' | 'literal';

export const MAX_VARIABLE_NAME_LENGTH = 64;
export const VARIABLE_TOKEN_NAME_PATTERN = /^[A-Za-z0-9_.-]+$/;
const BRACE_TOKEN_PATTERN = /^\$\{([A-Za-z0-9_.-]+)\}$/;
const ADMIN_SHARE_NAMES = ['ADMIN', 'IPC'];

function isAsciiLetter(ch: string): boolean {
  const code = ch.charCodeAt(0);
  return (code >= 65 && code <= 90) || (code >= 97 && code <= 122);
}

export function isValidTokenNameChar(ch: string): boolean {
  const code = ch.charCodeAt(0);
  return (
    (code >= 65 && code <= 90) ||
    (code >= 97 && code <= 122) ||
    (code >= 48 && code <= 57) ||
    ch === '_' ||
    ch === '.' ||
    ch === '-'
  );
}

export function isValidVariableTokenName(candidate: string): boolean {
  return VARIABLE_TOKEN_NAME_PATTERN.test(candidate);
}

export function isValidParsableVariableTokenName(candidate: string): boolean {
  if (!candidate || candidate.startsWith(' ') || candidate.endsWith(' ')) {
    return false;
  }
  for (let idx = 0; idx < candidate.length; idx++) {
    const ch = candidate[idx];
    if (ch !== ' ' && !isValidTokenNameChar(ch)) {
      return false;
    }
  }
  return true;
}

export function validateVariableName(name: string | null | undefined): string | null {
  if (!name || name.trim().length === 0) {
    return 'Please specify a Variable Name';
  }
  if (name.length > MAX_VARIABLE_NAME_LENGTH) {
    return `Variable Name must be at most ${MAX_VARIABLE_NAME_LENGTH} characters`;
  }
  if (!VARIABLE_TOKEN_NAME_PATTERN.test(name)) {
    return 'Variable Name may only contain letters, digits, underscores (_), dots (.), and hyphens (-)';
  }
  return null;
}

function isAdminShareDollarAt(value: string, dollarIndex: number): boolean {
  if (dollarIndex + 1 < value.length) {
    const next = value[dollarIndex + 1];
    if (next !== '\\' && next !== '/') {
      return false;
    }
  }

  if (
    dollarIndex >= 1 &&
    isAsciiLetter(value[dollarIndex - 1]) &&
    (dollarIndex === 1 ||
      value[dollarIndex - 2] === '\\' ||
      value[dollarIndex - 2] === '/')
  ) {
    return true;
  }

  for (const shareName of ADMIN_SHARE_NAMES) {
    if (
      dollarIndex >= shareName.length &&
      value
        .slice(dollarIndex - shareName.length, dollarIndex)
        .toUpperCase() === shareName
    ) {
      const prefixIdx = dollarIndex - shareName.length;
      if (
        prefixIdx === 0 ||
        value[prefixIdx - 1] === '\\' ||
        value[prefixIdx - 1] === '/'
      ) {
        return true;
      }
    }
  }

  return false;
}

function findClosingVariableTokenDollar(value: string, startIndex: number): number {
  for (let idx = startIndex; idx < value.length; idx++) {
    const ch = value[idx];
    if (ch === '$') {
      return idx;
    }
    if (ch !== ' ' && !isValidTokenNameChar(ch)) {
      return -1;
    }
  }
  return -1;
}

export function resolveTokenSyntaxProfile(
  locationKind?: VariableTokenSyntaxLocationKind,
  jsonPath = ''
): VariableTokenSyntaxProfile {
  if (
    locationKind === 'script-arguments' ||
    locationKind === 'deployment-definition'
  ) {
    const lowerPath = jsonPath.toLowerCase();
    if (lowerPath === 'scriptpath') {
      return 'literal';
    }
    if (
      lowerPath.startsWith('genericarguments.') ||
      lowerPath.startsWith('arguments.')
    ) {
      return 'brace-only';
    }
  }
  return 'standard';
}

export function parseVariableTokens(
  input: string,
  profile: VariableTokenSyntaxProfile = 'standard'
): ParsedVariableToken[] {
  if (input.length === 0) {
    return [];
  }

  if (profile === 'literal') {
    return [{ kind: 'static', value: input, rawText: input }];
  }

  if (profile === 'brace-only') {
    const braceMatch = BRACE_TOKEN_PATTERN.exec(input);
    if (braceMatch) {
      return [
        {
          kind: 'variable',
          variableName: braceMatch[1],
          rawText: input,
          syntax: 'brace'
        }
      ];
    }
    return [{ kind: 'static', value: input, rawText: input }];
  }

  const tokens: ParsedVariableToken[] = [];
  let cursor = 0;

  if (input.startsWith('fn:')) {
    const body = input.slice(3);
    tokens.push({
      kind: 'expression-prefix',
      rawText: 'fn:',
      expressionBody: body
    });
    cursor = 3;
  }

  // Exact parity with C# Dorc.Core.VariableResolution.PropertyParser + VariableTokenRules
  let buffer = '';

  const flushStatic = () => {
    if (buffer.length > 0) {
      tokens.push({ kind: 'static', value: buffer, rawText: buffer });
      buffer = '';
    }
  };

  let i = cursor;
  while (i < input.length) {
    const c = input[i];
    if (c !== '$') {
      buffer += c;
      i++;
      continue;
    }

    // Escaped literal dollar: $$ -> $
    if (i + 1 < input.length && input[i + 1] === '$') {
      flushStatic();
      tokens.push({ kind: 'escaped-dollar', value: '$', rawText: '$$' });
      i += 2;
      continue;
    }

    // Windows UNC admin/hidden shares (C$\, E$/, ADMIN$\, IPC$) are literal $
    if (isAdminShareDollarAt(input, i)) {
      buffer += '$';
      i += 1;
      continue;
    }

    // Standard $TokenName$ (canonical or legacy single-line space-separated name)
    const nextDollar = findClosingVariableTokenDollar(input, i + 1);
    if (nextDollar > i + 1) {
      const varName = input.slice(i + 1, nextDollar);
      if (isValidParsableVariableTokenName(varName)) {
        flushStatic();
        tokens.push({
          kind: 'variable',
          variableName: varName,
          rawText: `$${varName}$`,
          syntax: 'dollar'
        });
        i = nextDollar + 1;
        continue;
      }
    }

    flushStatic();
    tokens.push({ kind: 'unclosed-token', rawText: input.slice(i) });
    return tokens;
  }

  flushStatic();
  return tokens;
}

const SCRIPT_ARGUMENTS_ITEM_PATH_PATTERN =
  /^(?:genericarguments|arguments)\.\d+$/i;

export function extractReferencedVariableNames(
  data: unknown,
  locationKind?: VariableTokenSyntaxLocationKind
): string[] {
  const seen = new Set<string>();
  const ordered: string[] = [];

  const addName = (name: string) => {
    const trimmed = name.trim();
    if (!trimmed) {
      return;
    }
    if (!seen.has(trimmed)) {
      seen.add(trimmed);
      ordered.push(trimmed);
    }
  };

  const isScriptArgumentLocation =
    locationKind === 'script-arguments' ||
    locationKind === 'deployment-definition';

  const visit = (node: unknown, path: string) => {
    if (typeof node === 'string') {
      const profile = resolveTokenSyntaxProfile(locationKind, path);
      for (const token of parseVariableTokens(node, profile)) {
        if (token.kind === 'variable') {
          addName(token.variableName);
        }
      }
      return;
    }

    if (Array.isArray(node)) {
      for (let i = 0; i < node.length; i++) {
        const childPath = path ? `${path}.${i}` : String(i);
        visit(node[i], childPath);
      }
      return;
    }

    if (node !== null && typeof node === 'object') {
      if (typeof (node as Node).nodeType === 'number') {
        return;
      }
      const allEntries = Object.entries(node as Record<string, unknown>);
      const entries =
        isScriptArgumentLocation &&
        SCRIPT_ARGUMENTS_ITEM_PATH_PATTERN.test(path)
          ? allEntries.slice(0, 1)
          : allEntries;
      for (const [key, value] of entries) {
        const childPath = path ? `${path}.${key}` : key;
        const keyProfile = resolveTokenSyntaxProfile(locationKind, childPath);
        for (const token of parseVariableTokens(key, keyProfile)) {
          if (token.kind === 'variable') {
            addName(token.variableName);
          }
        }
        visit(value, childPath);
      }
    }
  };

  visit(data, '');
  return ordered;
}
