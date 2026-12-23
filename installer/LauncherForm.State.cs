using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using Microsoft.Win32;

namespace FO4Relay
{
    partial class LauncherForm
    {
        void SetState(LauncherState state, string detail)
        {
            _state = state;
            LocalTest.Trace("state " + state + " | " + detail);
            switch (state)
            {
                case LauncherState.Detecting:
                    lblHeroTitle.Text = "SCANNING";
                    lblHeroTitle.ForeColor = TEXT_300;
                    lblHeroSubtitle.Text = "Looking for Fallout 4 on this PC...";
                    lblHeroSubtitle.ForeColor = TEXT_200;
                    lblPathStatus.Text = "SCANNING...";
                    lblPathStatus.ForeColor = TEXT_300;
                    btnPlay.Enabled = false;
                    btnInstall.Enabled = false;
                    break;

                case LauncherState.NotFound:
                    lblHeroTitle.Text = "FALLOUT 4 NOT FOUND";
                    lblHeroTitle.ForeColor = DANGER;
                    lblHeroSubtitle.Text = "Fallout 4 was not found. Choose its folder under FILES.";
                    lblHeroSubtitle.ForeColor = TEXT_200;
                    lblPathStatus.Text = "NOT DETECTED";
                    lblPathStatus.ForeColor = DANGER;
                    btnPlay.Enabled = false;
                    btnInstall.Enabled = false;
                    break;

                case LauncherState.Ready:
                    lblHeroTitle.Text = "READY TO LAUNCH";
                    lblHeroTitle.ForeColor = ACCENT;
                    lblHeroSubtitle.Text = "";
                    lblHeroSubtitle.ForeColor = TEXT_200;
                    lblPathStatus.Text = "ALL FILES PRESENT";
                    lblPathStatus.ForeColor = ACCENT;
                    btnPlay.Enabled = true;
                    btnInstall.Enabled = true;
                    break;

                case LauncherState.NeedsInstall:
                    lblHeroTitle.Text = "UPDATE REQUIRED";
                    lblHeroTitle.ForeColor = DANGER;
                    lblHeroSubtitle.Text = detail;
                    lblHeroSubtitle.ForeColor = TEXT_200;
                    lblPathStatus.Text = detail;
                    lblPathStatus.ForeColor = DANGER;
                    btnPlay.Enabled = false;
                    btnInstall.Enabled = true;
                    break;

                case LauncherState.Installing:
                case LauncherState.Checking:
                case LauncherState.Downloading:
                    lblHeroTitle.Text =
                        state == LauncherState.Checking ? "SYNCING" :
                        state == LauncherState.Downloading ? "DOWNLOADING" :
                        (detail != null && detail.StartsWith("Removing") ? "UNINSTALLING" : "INSTALLING");
                    lblHeroTitle.ForeColor = AMBER;
                    lblHeroSubtitle.Text = string.IsNullOrEmpty(detail)
                        ? "Downloading the game files..."
                        : detail;
                    lblHeroSubtitle.ForeColor = TEXT_200;
                    lblPathStatus.Text = "LINK ACTIVE";
                    lblPathStatus.ForeColor = AMBER;
                    btnPlay.Enabled = false;
                    btnInstall.Enabled = false;
                    break;

                case LauncherState.Launching:
                    lblHeroTitle.Text = "ENTERING WASTELAND";
                    lblHeroTitle.ForeColor = ACCENT;
                    lblHeroSubtitle.Text = "Starting Fallout 4...";
                    lblHeroSubtitle.ForeColor = TEXT_200;
                    lblPathStatus.Text = "LAUNCH SEQUENCE";
                    lblPathStatus.ForeColor = ACCENT;
                    btnPlay.Enabled = false;
                    break;

                case LauncherState.Offline:
                    lblHeroTitle.Text = "HOST UNREACHABLE";
                    lblHeroTitle.ForeColor = AMBER;
                    lblHeroSubtitle.Text = "The update server does not answer. Starting with the files you have...";
                    lblHeroSubtitle.ForeColor = TEXT_200;
                    lblPathStatus.Text = "OFFLINE MODE";
                    lblPathStatus.ForeColor = AMBER;
                    btnPlay.Enabled = false;
                    break;

                case LauncherState.Error:
                    lblHeroTitle.Text = "SYSTEM ERROR";
                    lblHeroTitle.ForeColor = DANGER;
                    lblHeroSubtitle.Text = detail;
                    lblHeroSubtitle.ForeColor = DANGER;
                    lblPathStatus.Text = detail;
                    lblPathStatus.ForeColor = DANGER;
                    btnPlay.Enabled = false;
                    btnInstall.Enabled = true;
                    ShakeHeroCard();
                    break;
            }

            // No path change or uninstall while files are being written / the game starts.
            bool busy = state == LauncherState.Installing || state == LauncherState.Checking ||
                        state == LauncherState.Downloading || state == LauncherState.Launching;
            btnChange.Enabled = !busy;
            btnUninstall.Enabled = !busy;

            // A job start, a launch or a fault belongs on the monitor view.
            if (_view != 0 && (state == LauncherState.Installing || state == LauncherState.Checking ||
                state == LauncherState.Launching || state == LauncherState.Error))
                SetView(0);
            SyncMain();
            Invalidate();
        }

        void SetProgressValue(int value)
        {
            value = Math.Max(0, Math.Min(100, value));
            _progressValue = value;
            lblProgressPct.Text = value + "%";
            Invalidate();
        }

        void SetStatusLine(string text, Color color)
        {
            lblStatusLine.Text = text;
            lblStatusLine.ForeColor = color;
        }

    }
}
