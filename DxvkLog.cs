using System;
using Playnite.SDK;

namespace DxvkManager
{
    /// <summary>
    /// Optional detailed logging (Settings &gt; Advanced &gt; Verbose logging). Lines go to Playnite's
    /// regular log (extensions.log), prefixed so they are easy to find. Warnings and errors are
    /// always logged elsewhere; this only adds the step-by-step detail used for troubleshooting.
    /// </summary>
    internal static class DxvkLog
    {
        private static readonly ILogger logger = LogManager.GetLogger();

        internal static volatile bool Enabled;

        internal static void Verbose(string message)
        {
            if (!Enabled) return;
            try { logger.Info("DXVK Manager [verbose]: " + message); }
            catch { /* logging must never break a feature */ }
        }
    }
}
