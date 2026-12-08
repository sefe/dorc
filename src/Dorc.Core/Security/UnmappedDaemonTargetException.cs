namespace Dorc.Core.Security
{
    /// <summary>
    /// Thrown when a daemon control request targets a server or Windows service that is not
    /// mapped to the requested DOrc environment.
    /// </summary>
    public sealed class UnmappedDaemonTargetException : InvalidOperationException
    {
        public UnmappedDaemonTargetException(string message)
            : base(message)
        {
        }
    }
}
