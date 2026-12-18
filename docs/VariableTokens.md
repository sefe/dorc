# DOrc Variable Token & Naming Rules

DOrc resolves variable placeholders in deployment variables, bundle manifests, and script arguments using a strict, shared grammar enforced identically by the backend (`Dorc.Core.VariableResolution.PropertyParser` / `VariableTokenRules`) and frontend (`src/dorc-web/src/variable-resolution/variable-token-parser.ts`).

## 1. Variable Name Grammar

Every variable name and token identifier must match:

```text
^[A-Za-z0-9_.&-]+$
```

- **Allowed characters**: ASCII letters (`A-Z`, `a-z`), digits (`0-9`), underscore (`_`), dot (`.`), hyphen (`-`), and ampersand (`&`).
- **Forbidden characters**: whitespace (spaces, tabs), newlines (`\r`, `\n`), control characters, `$`, slashes (`/` or `\`), and punctuation outside `_`, `.`, `-`, `&`.
- **Maximum length (user-defined variables)**: `64` characters (matching `[deploy].[Property].[Name] NVARCHAR(64)`).

## 2. Token Delimiters & Profiles

| Context / Profile | Syntax | Example |
| --- | --- | --- |
| Standard (`standard`) | `$TokenName$` | `https://$HostName$/api/$ApiVersion$` |
| Script argument templates (`brace-only`) | `${TokenName}` | `${EnvironmentName}` |
| Literal fields (`literal`, e.g. `scriptPath`) | No interpolation | `\\files\scripts\deploy.ps1` |

## 3. Escaping & Special Prefixes

- **Literal dollar sign**: `$$` resolves to a single `$`.
  - Example: `$$$EnvName$$$` → `$` + `$EnvName$` + `$`.
- **Expression prefix**: A value beginning with `fn:` is evaluated as an expression after interpolating standard `$TokenName$` tokens inside the expression body.
  - Example: `fn:"$EnvironmentName$".ToLower()`.

## 4. Windows UNC Administrative Shares

Common Windows administrative/hidden share suffixes are treated as literal `$` characters rather than opening a variable token when immediately preceded by start-of-string, `\`, or `/`, and followed by `\`, `/`, or end-of-string:

- Single drive-letter shares: `C$`, `D$`, `E$`, … (`[A-Za-z]$`)
- Named admin shares: `ADMIN$`, `IPC$` (case-insensitive)

Example: `\\$ServerNames_App$\E$\Apps\$AppName$` parses `$ServerNames_App$` and `$AppName$` as variable tokens and preserves `\E$\` literally.

## 5. Invalid / Unclosed Tokens

Any `$` that is not `$$`, not a Windows admin share, and does not open a valid `$[A-Za-z0-9_.&-]+$` token is rejected:

- **Backend (`PropertyParser.Parse`)**: throws `InvalidOperationException`.
- **Frontend (`parseVariableTokens`)**: emits an `unclosed-token` segment so the UI can highlight the syntax error inline.

Both parsers are verified against the same shared fixture at `src/Dorc.Core.Tests/Fixtures/variable-token-parser-cases.json`.
