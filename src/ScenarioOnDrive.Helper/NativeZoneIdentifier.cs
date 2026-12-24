using System.Runtime.InteropServices;

namespace ScenarioOnDrive.Helper
{
    /// <summary>
    /// Removes NTFS Zone.Identifier (Mark of the Web) alternate data stream from downloaded binaries
    /// so BveEX and Windows .NET Framework load plugins cleanly.
    /// </summary>
    internal static class NativeZoneIdentifier
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeleteFileW(string lpFileName);

        public static void RemoveZoneIdentifier(string filePath)
        {
            if (string.IsNullOrEmpty(filePath))
            {
                return;
            }
            // Returns false if stream does not exist; safe to ignore.
            DeleteFileW(filePath + ":Zone.Identifier");
        }
    }
}
