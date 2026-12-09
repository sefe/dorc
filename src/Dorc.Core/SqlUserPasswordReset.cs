using Dorc.ApiModel;
using Dorc.Core.Interfaces;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using System.Data;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace Dorc.Core
{
    public class SqlUserPasswordReset : ISqlUserPasswordReset
    {
        private const string HostPattern = @"(?:\(local\)|\[[0-9a-fA-F:]+\]|[a-zA-Z0-9._\-]+)";
        private const string ServerNamePattern = @"^(?:(?:(?:tcp|np|lpc):)?" + HostPattern + @"(?:\\[a-zA-Z0-9_$#\-]+)?(?:,[0-9]{1,5})?|(?:np:)?\\\\" + HostPattern + @"\\pipe\\[a-zA-Z0-9_.$#\-]+(?:\\[a-zA-Z0-9_.$#\-]+)*)$";
        private const string SqlLoginIdentifierPattern = @"^[a-zA-Z0-9_.\-' ()&]{1,128}$";
        internal const string AlterLoginParameterizedSql =
            "DECLARE @stmt nvarchar(600) = N'ALTER LOGIN ' + QUOTENAME(@loginName, '[') + N' WITH PASSWORD = N' + QUOTENAME(@newPassword, ''''); IF @stmt IS NULL THROW 50000, 'Invalid SQL login parameter.', 1; EXEC sys.sp_executesql @stmt;";
        private readonly ILogger _logger;

        public SqlUserPasswordReset(ILogger<SqlUserPasswordReset> logger)
        {
            _logger = logger;
        }

        public ApiBoolResult ResetSqlUserPassword(string targetDbServer, string username)
        {
            try
            {
                string connectionString = BuildConnectionString(targetDbServer);
                ValidateSqlLoginIdentifier(username);

                using var objConn = new SqlConnection(connectionString);
                using var objCmd = CreateAlterLoginCommand(objConn, username);
                objConn.Open();

                objCmd.ExecuteNonQuery();
                return new ApiBoolResult { Result = true };
            }
            catch (Exception e)
            {
                string safeTargetDbServer = (targetDbServer ?? string.Empty).Replace("\r", string.Empty).Replace("\n", string.Empty);
                var msg = $"Wasn't able to reset password on {safeTargetDbServer}";
                _logger.LogError(
                    e,
                    "Wasn't able to reset password on {TargetDbServer}",
                    safeTargetDbServer);
                return new ApiBoolResult { Result = false, Message = msg + "\n" + e.Message };
            }
        }

        internal static SqlCommand CreateAlterLoginCommand(SqlConnection connection, string username)
        {
            ArgumentNullException.ThrowIfNull(connection);
            ValidateSqlLoginIdentifier(username);

            var command = new SqlCommand(AlterLoginParameterizedSql, connection);
            command.Parameters.Add(new SqlParameter("@loginName", SqlDbType.NVarChar, 128) { Value = username });
            command.Parameters.Add(new SqlParameter("@newPassword", SqlDbType.NVarChar, 128) { Value = username });
            return command;
        }

        internal static string BuildConnectionString(string targetDbServer)
        {
            if (string.IsNullOrWhiteSpace(targetDbServer))
            {
                throw new ArgumentException("Target database server name is invalid.", nameof(targetDbServer));
            }

            string trimmedTargetDbServer = targetDbServer.Trim();
            if (trimmedTargetDbServer.Any(ch => ch == ';' || char.IsWhiteSpace(ch) || char.IsControl(ch) || ch == '\'' || ch == '"')
                || !Regex.IsMatch(trimmedTargetDbServer, ServerNamePattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
                || !HasValidBracketedIpLiteralIfPresent(trimmedTargetDbServer))
            {
                throw new ArgumentException("Target database server name is invalid.", nameof(targetDbServer));
            }

            return new SqlConnectionStringBuilder
            {
                DataSource = trimmedTargetDbServer,
                InitialCatalog = "master",
                IntegratedSecurity = true,
                TrustServerCertificate = true
            }.ConnectionString;
        }

        private static bool HasValidBracketedIpLiteralIfPresent(string targetDbServer)
        {
            int openBracket = targetDbServer.IndexOf('[');
            if (openBracket < 0)
            {
                return true;
            }

            int closeBracket = targetDbServer.IndexOf(']', openBracket + 1);
            if (closeBracket <= openBracket + 1)
            {
                return false;
            }

            string literal = targetDbServer.Substring(openBracket + 1, closeBracket - openBracket - 1);
            return IPAddress.TryParse(literal, out var address) && address.AddressFamily == AddressFamily.InterNetworkV6;
        }

        internal static void ValidateSqlLoginIdentifier(string username)
        {
            if (string.IsNullOrWhiteSpace(username)
                || char.IsWhiteSpace(username[0])
                || char.IsWhiteSpace(username[^1])
                || username.Any(ch => char.IsControl(ch) || (char.IsWhiteSpace(ch) && ch != ' '))
                || !Regex.IsMatch(username, SqlLoginIdentifierPattern, RegexOptions.CultureInvariant))
            {
                throw new ArgumentException("SQL login name contains invalid characters.", nameof(username));
            }
        }

        internal static string BuildAlterLoginStatement(string username)
        {
            ValidateSqlLoginIdentifier(username);

            using var builder = new SqlCommandBuilder();
            string quotedIdentifier = builder.QuoteIdentifier(username);
            string quotedPasswordLiteral = QuoteSqlUnicodeLiteral(username);

            return $"ALTER LOGIN {quotedIdentifier} WITH PASSWORD = {quotedPasswordLiteral}";
        }

        internal static string QuoteSqlUnicodeLiteral(string value)
        {
            return "N'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
        }
    }
}