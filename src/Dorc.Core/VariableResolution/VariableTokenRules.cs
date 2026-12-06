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
        /// ASCII letters (A-Z, a-z), digits (0-9), underscore (_), dot (.), or hyphen (-).
        /// </summary>
        public static bool IsValidTokenNameCharacter(char c)
        {
            return (c >= 'A' && c <= 'Z')
                || (c >= 'a' && c <= 'z')
                || (c >= '0' && c <= '9')
                || c == '_'
                || c == '.'
                || c == '-';
        }

        /// <summary>
        /// Returns true if <paramref name="candidate"/> is a non-empty valid token name
        /// matching <c>^[A-Za-z0-9_.-]+$</c>.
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
        /// Returns true if <paramref name="candidate"/> is allowed inside a parsed <c>$...$</c> token.
        /// Accepts canonical names (<see cref="IsValidTokenName"/>) as well as legacy single-line
        /// space-separated variable names (e.g. <c>$valid property name$</c>) without leading or
        /// trailing spaces, while still rejecting newlines, tabs, slashes, and control characters.
        /// </summary>
        public static bool IsValidParsableTokenName(string? candidate)
        {
            if (string.IsNullOrEmpty(candidate) || candidate[0] == ' ' || candidate[^1] == ' ')
            {
                return false;
            }

            foreach (var c in candidate)
            {
                if (c != ' ' && !IsValidTokenNameCharacter(c))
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
                error = "Variable Name may only contain letters, digits, underscores (_), dots (.), and hyphens (-)";
                return false;
            }

            error = string.Empty;
            return true;
        }
    }
}
