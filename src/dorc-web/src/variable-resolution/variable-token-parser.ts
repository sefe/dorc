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

const BRACE_TOKEN_PATTERN = /^\$\{([A-Za-z0-9_.-]+)\}$/;

export function isAdminShareDollarAt(
  input: string,
  dollarIndex: number
): boolean {
  if (dollarIndex + 1 < input.length) {
    const next = input[dollarIndex + 1];
    if (next !== '\\' && next !== '/') {
      return false;
    }
  }

  if (dollarIndex >= 1 && /^[A-Za-z]$/.test(input[dollarIndex - 1])) {
    if (
      dollarIndex === 1 ||
      input[dollarIndex - 2] === '\\' ||
      input[dollarIndex - 2] === '/'
    ) {
      return true;
    }
  }

  for (const shareName of ['ADMIN', 'IPC']) {
    if (
      dollarIndex >= shareName.length &&
      input
        .slice(dollarIndex - shareName.length, dollarIndex)
        .toUpperCase() === shareName
    ) {
      const prefixIdx = dollarIndex - shareName.length;
      if (
        prefixIdx === 0 ||
        input[prefixIdx - 1] === '\\' ||
        input[prefixIdx - 1] === '/'
      ) {
        return true;
      }
    }
  }

  return false;
}

export function isValidVariableTokenName(candidate: string): boolean {
  if (!candidate || candidate.trim().length === 0) {
    return false;
  }
  for (let i = 0; i < candidate.length; i++) {
    const c = candidate[i];
    if (
      c === '$' ||
      c === '\\' ||
      c === '\r' ||
      c === '\n' ||
      c === '{' ||
      c === '}'
    ) {
      return false;
    }
  }
  return true;
}

export function findClosingVariableTokenDollar(
  value: string,
  startIndex: number
): number {
  for (let idx = startIndex; idx < value.length; idx++) {
    const c = value[idx];
    if (c === '$') {
      return idx;
    }
    if (
      c === '\\' ||
      c === '\r' ||
      c === '\n' ||
      c === '{' ||
      c === '}'
    ) {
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

  let staticStart = cursor;

  while (cursor < input.length) {
    if (input[cursor] !== '$') {
      cursor++;
      continue;
    }

    const nextIdx = cursor + 1;

    // Already-escaped $$
    if (nextIdx < input.length && input[nextIdx] === '$') {
      if (cursor > staticStart) {
        const slice = input.slice(staticStart, cursor);
        tokens.push({ kind: 'static', value: slice, rawText: slice });
      }
      tokens.push({ kind: 'escaped-dollar', value: '$', rawText: '$$' });
      cursor += 2;
      staticStart = cursor;
      continue;
    }

    // Windows admin/hidden share like E$\, C$/, ADMIN$\, IPC$\ -> literal $
    if (isAdminShareDollarAt(input, cursor)) {
      cursor++;
      continue;
    }

    // Standard $VariableName$ token with valid characters
    if (nextIdx < input.length) {
      const closingIdx = findClosingVariableTokenDollar(input, nextIdx);
      if (closingIdx > nextIdx) {
        const varName = input.slice(nextIdx, closingIdx);
        if (isValidVariableTokenName(varName)) {
          if (cursor > staticStart) {
            const slice = input.slice(staticStart, cursor);
            tokens.push({ kind: 'static', value: slice, rawText: slice });
          }
          const rawToken = input.slice(cursor, closingIdx + 1);
          tokens.push({
            kind: 'variable',
            variableName: varName,
            rawText: rawToken,
            syntax: 'dollar'
          });
          cursor = closingIdx + 1;
          staticStart = cursor;
          continue;
        }
      }
    }

    if (cursor > staticStart) {
      const slice = input.slice(staticStart, cursor);
      tokens.push({ kind: 'static', value: slice, rawText: slice });
    }
    const unclosedSlice = input.slice(cursor);
    tokens.push({ kind: 'unclosed-token', rawText: unclosedSlice });
    return tokens;
  }

  if (cursor > staticStart) {
    const tail = input.slice(staticStart, cursor);
    tokens.push({ kind: 'static', value: tail, rawText: tail });
  }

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
