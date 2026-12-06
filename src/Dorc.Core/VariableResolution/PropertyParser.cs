using System.Linq;
using System.Text;

namespace Dorc.Core.VariableResolution
{
    public class PropertyParser
    {
        private const char EscapeCharacter = '$';
        private static readonly string[] AdminShareNames = ["ADMIN", "IPC"];

        public IEnumerable<Token> Parse(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                yield break;
            }

            var currentValue = new StringBuilder();
            var i = 0;

            while (i < value.Length)
            {
                if (value[i] != EscapeCharacter)
                {
                    currentValue.Append(value[i]);
                    i++;
                    continue;
                }

                // Escaped literal dollar: $$ -> $
                if (i + 1 < value.Length && value[i + 1] == EscapeCharacter)
                {
                    currentValue.Append(EscapeCharacter);
                    i += 2;
                    continue;
                }

                // Windows UNC admin/hidden shares (e.g. C$\, E$/, ADMIN$\, IPC$) are literal $
                if (IsAdminShareDollarAt(value, i))
                {
                    currentValue.Append(EscapeCharacter);
                    i += 1;
                    continue;
                }

                // Standard $TokenName$ (canonical or legacy single-line space-separated name)
                var nextDollar = FindClosingPropertyTokenDollar(value, i + 1);
                if (nextDollar > i + 1)
                {
                    var candidate = value.Substring(i + 1, nextDollar - (i + 1));
                    if (VariableTokenRules.IsValidParsableTokenName(candidate))
                    {
                        if (currentValue.Length > 0)
                        {
                            yield return new StaticToken(currentValue.ToString());
                            currentValue.Clear();
                        }

                        yield return new PropertyToken(candidate);
                        i = nextDollar + 1;
                        continue;
                    }
                }

                throw new InvalidOperationException($"Cannot parse property string '{value}'");
            }

            if (currentValue.Length > 0)
            {
                yield return new StaticToken(currentValue.ToString());
            }
        }

        private static int FindClosingPropertyTokenDollar(string value, int startIndex)
        {
            for (var idx = startIndex; idx < value.Length; idx++)
            {
                var ch = value[idx];
                if (ch == EscapeCharacter)
                {
                    return idx;
                }

                if (ch != ' ' && !VariableTokenRules.IsValidTokenNameCharacter(ch))
                {
                    return -1;
                }
            }

            return -1;
        }

        private static bool IsAdminShareDollarAt(string value, int dollarIndex)
        {
            // Must be followed by \, /, or end of string (and not another $)
            if (dollarIndex + 1 < value.Length)
            {
                var next = value[dollarIndex + 1];
                if (next != '\\' && next != '/')
                {
                    return false;
                }
            }

            // Single drive letter before $: e.g. C$, E$ at index 0 or after \ or /
            if (dollarIndex >= 1 &&
                char.IsAsciiLetter(value[dollarIndex - 1]) &&
                (dollarIndex == 1 || value[dollarIndex - 2] == '\\' || value[dollarIndex - 2] == '/'))
            {
                return true;
            }

            // ADMIN$ or IPC$ at start or after \ or /
            return AdminShareNames
                .Where(shareName =>
                    dollarIndex >= shareName.Length &&
                    string.Compare(value, dollarIndex - shareName.Length, shareName, 0, shareName.Length, StringComparison.OrdinalIgnoreCase) == 0)
                .Any(shareName =>
                {
                    var prefixIdx = dollarIndex - shareName.Length;
                    return prefixIdx == 0 || value[prefixIdx - 1] == '\\' || value[prefixIdx - 1] == '/';
                });
        }
    }
}