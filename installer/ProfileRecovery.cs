using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows.Forms;

namespace FO4Relay
{
    // Retry the complete profile operation after it releases its lease. Never
    // treat an inaccessible original as a missing file or discard its journal.
    static class ProfileRecovery
    {
        internal static bool CloudUnavailable(Exception error)
        {
            for (var e = error; e != null; e = e.InnerException)
            {
                switch (unchecked((uint)e.HResult))
                {
                    case 0x8007016A: // provider not running
                    case 0x80070184: // network unavailable
                    case 0x80070194: // provider terminated
                    case 0x800701AA: // request timeout
                        return true;
                }
            }
            return false;
        }

        static void OfferOneDrive()
        {
            foreach (var folder in new[] { Environment.SpecialFolder.ProgramFiles,
                                            Environment.SpecialFolder.ProgramFilesX86,
                                            Environment.SpecialFolder.LocalApplicationData })
            {
                string root = Environment.GetFolderPath(folder);
                if (string.IsNullOrEmpty(root)) continue;
                string path = folder == Environment.SpecialFolder.LocalApplicationData
                    ? Path.Combine(root, "Microsoft", "OneDrive", "OneDrive.exe")
                    : Path.Combine(root, "Microsoft OneDrive", "OneDrive.exe");
                if (!File.Exists(path)) continue;
                if (MessageBox.Show("Windows can't access your cloud-synced Fallout 4 settings.\n\nOpen OneDrive now?",
                    "Glow RP", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                {
                    try { using (Process.Start(new ProcessStartInfo(path) { UseShellExecute = false })) { } }
                    catch (Win32Exception) { /* The retry prompt also covers manual startup. */ }
                }
                return;
            }
        }

        internal static T Run<T>(Func<T> operation, Func<bool> retry = null)
        {
            while (true)
            {
                try { return operation(); }
                catch (IOException ex) when (CloudUnavailable(ex))
                {
                    if (retry == null)
                    {
                        OfferOneDrive();
                        retry = () => MessageBox.Show(
                            "Sign in to OneDrive and resume syncing. In File Explorer, right-click this folder and choose " +
                            "\"Always keep on this device\".\n\n" + GameSettings.MyGamesDir +
                            "\n\nWait for the green checkmark, then select Retry. Keep your original files.",
                            "Fallout 4 settings unavailable", MessageBoxButtons.RetryCancel,
                            MessageBoxIcon.Warning) == DialogResult.Retry;
                    }
                    if (!retry()) throw new IOException("Resume OneDrive sync for Fallout 4 settings, then retry.", ex);
                }
            }
        }
    }
}
