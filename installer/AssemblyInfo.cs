using System.Reflection;
using System.Runtime.InteropServices;

// Assembly metadata. Defender/SmartScreen heuristics score anonymous,
// unsigned, low-prevalence executables much more aggressively — a binary
// with no company/product/version info looks machine-generated. This won't
// guarantee a pass (only code-signing reputation does), but it removes the
// cheapest red flags. Bump AssemblyFileVersion when shipping launcher
// changes so friends' quarantine reports can be matched to a build.

[assembly: AssemblyTitle("Glow RP Launcher")]
[assembly: AssemblyDescription("Launcher and updater for the Glow RP Fallout 4 multiplayer mod (glowrp.online)")]
[assembly: AssemblyCompany("Glow RP")]
[assembly: AssemblyProduct("Glow RP Launcher")]
[assembly: AssemblyCopyright("Glow RP 2026")]
[assembly: AssemblyVersion("1.5.3.11")]
[assembly: AssemblyFileVersion("1.5.3.11")]
[assembly: ComVisible(false)]
