using System.Security.Cryptography;
using System.Text;
using ScenarioOnDrive.Core.Drive;

namespace ScenarioOnDrive.Helper
{
    /// <summary>
    /// Encrypts OAuth tokens using Windows DPAPI scoped to the current user account.
    /// </summary>
    internal sealed class DpapiTokenProtector : ITokenProtector
    {
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("ScenarioOnDrive.OAuthToken.v1");

        public byte[] Protect(byte[] plainBytes)
        {
            return ProtectedData.Protect(plainBytes, Entropy, DataProtectionScope.CurrentUser);
        }

        public byte[] Unprotect(byte[] protectedBytes)
        {
            return ProtectedData.Unprotect(protectedBytes, Entropy, DataProtectionScope.CurrentUser);
        }
    }
}
