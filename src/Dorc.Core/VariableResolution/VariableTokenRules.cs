namespace Dorc.Core.VariableResolution
{
    /// <summary>
    /// Canonical DOrc variable token and variable naming rules shared across
    /// token parsing (<see cref="PropertyParser"/>), variable creation validation,
    /// and the frontend token parser.
    /// </summary>
    public static class VariableTokenRules
    {
        /// <summary>
        /// Maximum length of a user-defined variable name (matches [deploy].[Property].[Name] NVARCHAR(64)).
        /// </summary>
        public const int MaxVariableNameLength = 64;

        /// <summary>
        /// Returns true if <paramref name="c"/> is allowed inside a DOrc variable token name:
        /// ASCII letters (A-Z, a-z), digits (0-9), underscore (_), dot (.), hyphen (-), or ampersand (&amp;).
        /// </summary>
        public static bool IsValidTokenNameCharacter(char c)
        {
            return (c >= 'A' && c <= 'Z')
                || (c >= 'a' && c <= 'z')
                || (c >= '0' && c <= '9')
                || c == '_'
                || c == '.'
                || c == '-'
                || c == '&';
        }

        /// <summary>
        /// Returns true if <paramref name="candidate"/> is a non-empty valid token name
        /// matching <c>^[A-Za-z0-9_.&amp;-]+$</c>.
        /// </summary>
        public static bool IsValidTokenName(string? candidate)
        {
            if (string.IsNullOrEmpty(candidate))
            {
                return false;
            }

            foreach (var c in candidate)
            {
                if (!IsValidTokenNameCharacter(c))
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Validates a user-defined variable name for creation.
        /// </summary>
        public static bool TryValidateVariableName(string? name, out string error)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                error = "Please specify a Variable Name";
                return false;
            }

            if (name.Length > MaxVariableNameLength)
            {
                error = $"Variable Name must be at most {MaxVariableNameLength} characters";
                return false;
            }

            if (!IsValidTokenName(name))
            {
                error = "Variable Name may only contain letters, digits, underscores (_), dots (.), hyphens (-), and ampersands (&)";
                return false;
            }

            error = string.Empty;
            return true;
        }
    }
}
