using System;
using System.Collections.Generic;

namespace DxvkManager.Dxvk
{
    /// <summary>
    /// Which DXVK-provided DLL is targeted. Bitflags so a game can run any subset
    /// (e.g. only d3d9 for an old title, or all four for a game that touches multiple APIs).
    /// </summary>
    [Flags]
    public enum DxvkModule
    {
        None = 0,
        D3D9 = 1,
        D3D10Core = 2,
        D3D11 = 4,
        Dxgi = 8,

        /// <summary>d3d8.dll — Direct3D 8 on top of DXVK's d3d9.dll (DXVK 2.4 and newer ship it).</summary>
        D3D8 = 16,

        /// <summary>ddraw.dll from D7VK — DirectDraw / Direct3D 7 and older (32-bit games).</summary>
        DDraw = 32,

        /// <summary>The classic DXVK set (Direct3D 9-11). D3D8 and DDraw are added per game when detected.</summary>
        All = D3D9 | D3D10Core | D3D11 | Dxgi
    }

    public enum DxvkVariant
    {
        Standard,   // doitsujin/dxvk
        GplAsync,   // dxvk-gplasync fork, persisted shader cache
        LowLatency, // netborg-afps/dxvk-low-latency fork, low-latency frame pacing
        GplAll,     // Digger1955/dxvk-gplall: gplasync + low latency + extras in one package
        D7vk        // WinterSnowfall/d7vk: ddraw.dll for DirectDraw / Direct3D 7 and older (add-on, not a full DXVK build)
    }

    public enum GameArchitecture
    {
        Unknown,
        X86,
        X64
    }

    /// <summary>
    /// Graphics API a game's executable imports, as detected by walking its PE import
    /// table. Used to decide whether (and how) to auto-inject DXVK.
    /// OpenGL and Vulkan are detection-only outcomes — DXVK is a Direct3D→Vulkan
    /// translation layer, so it has no module to inject for either, but recognizing
    /// them explicitly (rather than falling through to Unknown or a wrong D3D guess)
    /// lets the UI tell the user plainly why DXVK doesn't apply.
    /// </summary>
    public enum DxvkApiVersion
    {
        Unknown,
        D3D9,
        D3D10,
        D3D11,
        D3D12,
        OpenGL,
        Vulkan,
        D3D7,   // appended last so saved per-game values keep their meaning
        D3D8
    }

    /// <summary>
    /// Outcome of inspecting a game's exe. Carries more than just the winning API so the UI
    /// can explain *why* (Evidence) and so games that genuinely use two APIs get both of
    /// their DXVK modules injected instead of a coin-flip between them.
    /// </summary>
    public class DxvkDetectionResult
    {
        /// <summary>Best single guess — what the UI shows as "the" API.</summary>
        public DxvkApiVersion Api { get; set; } = DxvkApiVersion.Unknown;

        /// <summary>
        /// Other D3D9/10/11 APIs the exe credibly uses as well (scored within 2x of the winner).
        /// Typical for engines that ship several renderers in one exe (e.g. UE3 titles with
        /// both a D3D9 and a D3D11 path). DXVK's modules are independent DLLs, so injecting
        /// the union is harmless and guarantees whichever renderer the game picks is covered.
        /// </summary>
        public List<DxvkApiVersion> AlsoApis { get; } = new List<DxvkApiVersion>();

        /// <summary>True if the verdict came from the exe's import tables rather than weaker hints.</summary>
        public bool FromImportTable { get; set; }

        /// <summary>True if the verdict came from a launch argument, Vulkan evidence in the exe, or the game's own DLLs (see <see cref="GraphicsApiDetector"/>).</summary>
        public bool FromHint { get; set; }

        /// <summary>Short human-readable reasons behind the verdict, most important first.</summary>
        public List<string> Evidence { get; } = new List<string>();
    }

    /// <summary>
    /// Per-game DXVK state, persisted via DxvkGameConfigStore.
    /// </summary>
    public class DxvkGameConfig
    {
        public bool Enabled { get; set; }

        /// <summary>Stops automatic injection after the user removes DXVK.</summary>
        public bool AutoInjectDisabled { get; set; }

        /// <summary>Free-text label for what was injected — typically the DXVK folder name (e.g. "dxvk-2.4"), not a resolved version.</summary>
        public string InstalledVersion { get; set; }

        public DxvkVariant Variant { get; set; } = DxvkVariant.Standard;
        public DxvkModule ActiveModules { get; set; } = DxvkModule.All;

        /// <summary>Status from applying a built-in per-game DXVK configuration profile, if any.</summary>
        public string ConfigProfileStatus { get; set; }

        /// <summary>
        /// Optional note when the injector automatically cleared another mod's proxy DLLs
        /// (currently only ReShade) so DXVK could take the name.
        /// </summary>
        public string AutoClearedNote { get; set; }

        /// <summary>
        /// User-picked exe path, set via the "Browse..." button when auto-detection guesses
        /// wrong (multi-exe titles, launcher stubs, etc.). When set, this is used instead of
        /// the Play Action / folder-scan guess for every future Detect/Inject.
        /// </summary>
        public string ManualExePath { get; set; }

        /// <summary>
        /// The exact folder DXVK's dlls were copied into (the resolved exe's own directory,
        /// which for many titles is a subfolder like Binaries\x64 rather than the top-level
        /// install directory). Remove must delete from this exact folder rather than
        /// re-resolving the exe path, since a later exe-resolution change (a manual override
        /// edited afterward, a game update that adds/renames a Play Action) could otherwise
        /// point removal at the wrong directory and leave the injected dlls orphaned.
        /// Null for configs written before this field existed; callers should fall back to
        /// re-resolving the exe's directory in that case.
        /// </summary>
        public string InjectedDirectory { get; set; }

        /// <summary>
        /// User-forced Direct3D API, set via the "DirectX version" preset picker as a
        /// fallback when PE-based auto-detection (<see cref="DxvkInjectionService.DetectDirectXVersion"/>)
        /// can't run at all (packed/obfuscated exe) or guesses wrong. <see cref="DxvkApiVersion.Unknown"/>
        /// (the default) means "no override — keep auto-detecting", so old configs without
        /// this field deserialize to Auto with no migration needed.
        /// </summary>
        public DxvkApiVersion ManualApiVersion { get; set; } = DxvkApiVersion.Unknown;

        /// <summary>
        /// User-forced architecture, set via the same preset picker. <see cref="GameArchitecture.Unknown"/>
        /// (the default) means "no override — keep reading it from the exe's PE header".
        /// </summary>
        public GameArchitecture ManualArchitecture { get; set; } = GameArchitecture.Unknown;
    }
}
