using System;
using System.Security.Cryptography;
using System.Text;

namespace EnOps
{
    internal static class Auth
    {
        public static bool ValidateToken(string expectedToken, string providedToken)
        {
            if (string.IsNullOrEmpty(expectedToken) || string.IsNullOrEmpty(providedToken))
                return false;

            var a = Encoding.UTF8.GetBytes(expectedToken);
            var b = Encoding.UTF8.GetBytes(providedToken);
            if (a.Length != b.Length)
                return false;

            int diff = 0;
            for (int i = 0; i < a.Length; i++)
                diff |= a[i] ^ b[i];
            return diff == 0;
        }
    }
}
