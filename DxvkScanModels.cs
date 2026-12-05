using System;
using System.Collections.Generic;
using System.Linq;
using DxvkManager.Dxvk;

namespace DxvkManager
{
    /// <summary>
    /// One row in the library scan results list. Bindable so the DataGrid's checkbox
    /// column and live status text update in place as a bulk inject runs.
    /// </summary>
    public class DxvkGameScanResult : ObservableObject
    {
        public Guid GameId { get; set; }
        public string GameName { get; set; }
        public string InstallDirectory { get; set; }

        /// <summary>
        /// Full path of the exe detection actually resolved to. DXVK must be injected next
        /// to this file's own folder, not InstallDirectory — many titles put the real binary
        /// in a subfolder (Binaries\x64, Bin64, etc.) rather than the install root.
        /// </summary>
        public string ExePath { get; set; }

        public DxvkApiVersion DetectedApi { get; set; } = DxvkApiVersion.Unknown;
        /// <summary>Other D3D APIs the exe also uses (their modules are injected too).</summary>
        public List<DxvkApiVersion> AlsoApis { get; set; } = new List<DxvkApiVersion>();
        public GameArchitecture Architecture { get; set; } = GameArchitecture.Unknown;
        public DxvkModule SuggestedModules { get; set; } = DxvkModule.None;

        /// <summary>True if this title looks like a DX9–DX11 game DXVK can be injected into.</summary>
        public bool Eligible { get; set; }

        private bool alreadyInjected;
        public bool AlreadyInjected
        {
            get => alreadyInjected;
            set => SetValue(ref alreadyInjected, value);
        }

        private bool selected;
        /// <summary>Bound to the row checkbox; only meaningful for eligible, not-yet-injected rows.</summary>
        public bool Selected
        {
            get => selected;
            set => SetValue(ref selected, value);
        }

        private string statusText;
        public string StatusText
        {
            get => statusText;
            set => SetValue(ref statusText, value);
        }

        public string ApiLabel => DetectedApi == DxvkApiVersion.Unknown
            ? "Unknown"
            : string.Join(" + ", new[] { DetectedApi }.Concat(AlsoApis ?? new List<DxvkApiVersion>()));
        public string ArchLabel => Architecture == GameArchitecture.Unknown ? "?" : Architecture.ToString();
    }
}
