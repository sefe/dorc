using System.ComponentModel;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Security;
using Dorc.Core.Security;
using Microsoft.Extensions.Logging;

namespace Dorc.Monitor.RunnerProcess
{
    [SupportedOSPlatform("windows")]
    internal partial class ProcessSecurityContextBuilder
    {
        private readonly ILogger logger;

        public string UserName { get; set; } = string.Empty;
        public string Domain { get; set; } = string.Empty;
        private ProcessSecurityContextBuilder() { }

        internal ProcessSecurityContextBuilder(ILogger logger)
        {
            this.logger = logger;
        }

        /// <summary>
        /// Logs the deployment account on and assembles what CreateProcessAsUser needs to
        /// start a Runner as it.
        /// </summary>
        /// <remarks>
        /// Client code is responsible for disposing of the built instance of <see cref="ProcessSecurityContext"/>.
        ///
        /// The logon type remains LOGON32_LOGON_NETWORK_CLEARTEXT, reassessed rather than
        /// changed. Deployment scripts reach target servers and script shares over the network
        /// as this account, which requires a logon that retains the credential for outbound
        /// authentication; the alternatives either drop it or demand the interactive logon
        /// right on every Monitor host. The password stays in a <see cref="SecureString"/> until
        /// it is marshalled directly into the Windows logon call.
        /// </remarks>
        public ProcessSecurityContext Build(SecureString password)
        {
            #region Verification
            if (string.IsNullOrEmpty(this.UserName))
            {
                throw new Exception("Runner process SecurityContext can't be anonymous. 'UserName' should be specified.");
            }

            bool userNameSpecifiesAuthority = this.UserName.Contains('\\') || this.UserName.Contains('@');
            if (!userNameSpecifiesAuthority && string.IsNullOrEmpty(this.Domain))
            {
                throw new Exception("Runner process SecurityContext can't be anonymous. 'Domain' should be specified.");
            }

            if (password == null || password.Length == 0)
            {
                throw new Exception("Runner process SecurityContext can't be anonymous. 'Password' should be specified.");
            }
            #endregion

            SafeAccessTokenHandle logonToken = LogOn(this.UserName, this.Domain, password);
            SafeAccessTokenHandle primaryToken = null;
            RunnerProcessSecurityDescriptor descriptor = null;
            try
            {
                primaryToken = DuplicateAsPrimaryToken(logonToken);
                descriptor = DescribeProcessAccess(logonToken, out var principalSid);

                var context = new ProcessSecurityContext(
                    primaryToken,
                    logonToken,
                    descriptor,
                    principalSid,
                    ProcessAttributes(descriptor),
                    ThreadAttributes());

                primaryToken = null;
                logonToken = null;
                descriptor = null;
                return context;
            }
            finally
            {
                descriptor?.Dispose();
                primaryToken?.Dispose();
                logonToken?.Dispose();
            }
        }

        private SafeAccessTokenHandle LogOn(string userName, string domain, SecureString password)
        {
            SafeAccessTokenHandle? token = null;
            try
            {
                token = WindowsLogon.LogOn(
                    userName, domain, password, LogonType.NetworkCleartext, LogonProvider.Default);

                // Named from the token Windows issued, not from the configured credential: the
                // token is what the Runner will run as, and the configured record is the one
                // thing this class must not write anywhere. SID-to-account translation is
                // best-effort so a lookup failure cannot abort deployment after a valid logon.
                using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
                {
                    var accountLabel = TryGetIdentityName(identity) ?? identity.User?.Value ?? "<unknown>";
                    this.logger.LogInformation("Logon succeeded for account '{Account}'.", accountLabel);
                }

                var acquiredToken = token;
                token = null;
                return acquiredToken;
            }
            catch (Win32Exception ex)
            {
                this.logger.LogError($"LogonUser failed with win32 error: {ex.NativeErrorCode}");
                throw new Exception($"Cannot process request under account {userName}", ex);
            }
            finally
            {
                token?.Dispose();
            }
        }

        private static string? TryGetIdentityName(WindowsIdentity identity)
        {
            try
            {
                return identity.Name;
            }
            catch (Exception ex) when (ex is IdentityNotMappedException or SystemException)
            {
                return null;
            }
        }

        private SafeAccessTokenHandle DuplicateAsPrimaryToken(SafeAccessTokenHandle logonToken)
        {
            var tokenAttributes = new Interop.Windows.Kernel32.Interop.Kernel32.SECURITY_ATTRIBUTES();

            var result = Interop.Windows.Advapi32.Interop.Advapi32.DuplicateTokenEx(
                logonToken.DangerousGetHandle(),
                0, // Zero requests the same access rights as the existing token.
                ref tokenAttributes,
                SECURITY_IMPERSONATION_LEVEL.SecurityImpersonation,
                TOKEN_TYPE.TokenPrimary,
                out var primaryToken);

            if (!result)
            {
                // Previously logged and allowed to continue, leaving primaryToken at zero and
                // surfacing as a confusing constructor failure two frames later.
                var winError = Marshal.GetLastWin32Error();
                this.logger.LogError($"DuplicateTokenEx failed with win32 error: {winError}");
                throw new Win32Exception(winError, "Could not derive a primary token for the Runner process.");
            }

            return new SafeAccessTokenHandle(primaryToken);
        }

        /// <summary>
        /// Builds the process descriptor from the logon token itself rather than by resolving
        /// the configured account name. The token is what the process will actually run as, so
        /// its user is the right principal by construction — and it needs no directory lookup,
        /// which keeps a transient directory-service fault from failing a deployment.
        /// </summary>
        private static RunnerProcessSecurityDescriptor DescribeProcessAccess(
            SafeAccessTokenHandle logonToken,
            out string principalSid)
        {
            using var runner = new WindowsIdentity(logonToken.DangerousGetHandle());
            principalSid = runner.User!.Value;

            return RunnerProcessSecurityDescriptor.AdmittingOnly(
                runner.User!,
                WindowsIdentity.GetCurrent().User!);
        }

        private static Interop.Windows.Kernel32.Interop.Kernel32.SECURITY_ATTRIBUTES ProcessAttributes(
            RunnerProcessSecurityDescriptor descriptor)
        {
            return new Interop.Windows.Kernel32.Interop.Kernel32.SECURITY_ATTRIBUTES
            {
                // The size of the attributes structure, which is what the field means. It was
                // previously set to the size of the security descriptor.
                nLength = (uint)Marshal.SizeOf<Interop.Windows.Kernel32.Interop.Kernel32.SECURITY_ATTRIBUTES>(),
                lpSecurityDescriptor = descriptor.Handle,
                bInheritHandle = true
            };
        }

        private static Interop.Windows.Kernel32.Interop.Kernel32.SECURITY_ATTRIBUTES ThreadAttributes()
        {
            return new Interop.Windows.Kernel32.Interop.Kernel32.SECURITY_ATTRIBUTES
            {
                nLength = (uint)Marshal.SizeOf<Interop.Windows.Kernel32.Interop.Kernel32.SECURITY_ATTRIBUTES>(),
                lpSecurityDescriptor = IntPtr.Zero,
                bInheritHandle = false
            };
        }
    }
}
