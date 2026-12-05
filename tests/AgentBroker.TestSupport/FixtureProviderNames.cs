using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

// Source-linked by the test suites and loaded by the PowerShell 5.1/7 fixture launchers.
// Only names from the calling user's software provider are returned.
namespace AgentBroker.TestSupport
{
    public static class FixtureProviderNames
    {
        public static string[] List()
        {
            const int noMoreItems = unchecked((int)0x8009002A);
            const int silent = 0x40;
            IntPtr provider;
            int result = NCryptOpenStorageProvider(out provider, "Microsoft Software Key Storage Provider", 0);
            if (result != 0) throw new CryptographicException(result);
            var names = new List<string>();
            IntPtr state = IntPtr.Zero;
            try
            {
                while (true)
                {
                    IntPtr entry;
                    result = NCryptEnumKeys(provider, IntPtr.Zero, out entry, ref state, silent);
                    if (result == noMoreItems) break;
                    if (result != 0) throw new CryptographicException(result);
                    try
                    {
                        var name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(entry));
                        if (name != null && name.StartsWith("AgentBroker.v1.", StringComparison.OrdinalIgnoreCase)) names.Add(name);
                    }
                    finally { NCryptFreeBuffer(entry); }
                }
                return names.ToArray();
            }
            finally
            {
                if (state != IntPtr.Zero) NCryptFreeBuffer(state);
                NCryptFreeObject(provider);
            }
        }

        [DllImport("ncrypt.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int NCryptOpenStorageProvider(out IntPtr provider, string name, int flags);
        [DllImport("ncrypt.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int NCryptEnumKeys(IntPtr provider, IntPtr scope, out IntPtr name, ref IntPtr state, int flags);
        [DllImport("ncrypt.dll", ExactSpelling = true)]
        private static extern int NCryptFreeBuffer(IntPtr buffer);
        [DllImport("ncrypt.dll", ExactSpelling = true)]
        private static extern int NCryptFreeObject(IntPtr handle);
    }
}
