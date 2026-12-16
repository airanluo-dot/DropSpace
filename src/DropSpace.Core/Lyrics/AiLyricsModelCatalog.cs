namespace DropSpace.Core.Lyrics;

public sealed record AiLyricsModelDescriptor(string Id, string Name, Uri DownloadUri, long Bytes, string Sha256);

public static class AiLyricsModelCatalog
{
    public static AiLyricsModelDescriptor Standard { get; } = new(
        "hy-mt2-standard", "Hy-MT2 1.8B Q4_K_M",
        new Uri("https://huggingface.co/tencent/Hy-MT2-1.8B-GGUF/resolve/a0c709d9fac510f2c807aa3af52872340dc37a4a/Hy-MT2-1.8B-Q4_K_M.gguf"),
        1_133_080_448,
        "dc5f44fcf1fa496ee7ad725982c0c8c553a4de00259b53af84c4b89fb0c06699");

    // Third-party Apache-2.0 quantization. Same parameter count; lower download/RAM,
    // not a promise of faster inference. Only this pinned file gets the EOS correction.
    public static AiLyricsModelDescriptor Compact { get; } = new(
        "hy-mt2-lightweight", "Hy-MT2 1.8B IQ3_S (experimental)",
        new Uri("https://huggingface.co/mradermacher/Hy-MT2-1.8B-i1-GGUF/resolve/9f5c7d98d8b625800775e6197e55c7ed38f2f33a/Hy-MT2-1.8B.i1-IQ3_S.gguf"),
        876_311_552,
        "46e67068820c68ac43ea9f304556c641e8c9dbf54efb14cef2b4dd540a30f12a");

    // Explicit opt-in Beta: frozen Tencent Q8 bytes evaluated with the official plaintext
    // per-line template. This does not promise real-time generation or semantic correctness.
    public static AiLyricsModelDescriptor PreviousPlain { get; } = new(
        "hy-mt2-18-q8-plain-beta", "Hy-MT2 1.8B Q8_0",
        new Uri("https://huggingface.co/tencent/Hy-MT2-1.8B-GGUF/resolve/a0c709d9fac510f2c807aa3af52872340dc37a4a/Hy-MT2-1.8B-Q8_0.gguf"),
        1_908_528_192,
        "5c3fe0b1408a5ceb0143184ef247b11b579c525f4b02b060e6c851bb76fef1a4");

    // Optional larger profile. Metadata and tensor types are verified at the pinned revision;
    // this is not a claim of measured lyric quality, latency or compatibility with every GPU.
    public static AiLyricsModelDescriptor PreviousLargePlain { get; } = new(
        "hy-mt2-7b-q8-plain-beta", "Hy-MT2 7B Q8_0",
        new Uri("https://huggingface.co/tencent/Hy-MT2-7B-GGUF/resolve/ab8472660ac61fac25f1af43fac2599d52a8a775/HY-MT2-7B-Q8_0.gguf"),
        7_981_928_896,
        "58b3ad55dd6f6fa08c695cddc34fb5f8f708a844f78ae10508071914b0ed67c0");

    // Current downloads are the unmodified official GGUFs. Existing Q8 files can
    // continue to serve the same tier until its replacement is installed.
    public static AiLyricsModelDescriptor ExperimentalPlain { get; } = new(
        "hy-mt3-18-q8-plain-beta", "Hy-MT3 1.8B Q8_0",
        new Uri("https://huggingface.co/tencent/Hy-MT3-1.8B-GGUF/resolve/02969629feae5b30a9c084179517a5de188f8862/Hy-MT3-1.8B-Q8_0.gguf"),
        1_908_528_448,
        "03e246991a57d31fe01ac203331e032eabd327ffd0098e570411b811f6119af8");

    public static AiLyricsModelDescriptor ExperimentalLargePlain { get; } = new(
        "hy-mt3-7b-q8-plain-beta", "Hy-MT3 7B Q8_0",
        new Uri("https://huggingface.co/tencent/Hy-MT3-7B-GGUF/resolve/4447cb3fa166b0a9b7219fe942a7fa979ac46423/Hy-MT3-7B-Q8_0.gguf"),
        8_725_748_608,
        "f116ef733c802630375183ba5f6c8f92506f2d354ed708f5b2b9efb7cf621849");

    public static IReadOnlyList<AiLyricsModelDescriptor> All { get; } = Array.AsReadOnly(new[] { ExperimentalPlain, ExperimentalLargePlain });

    public static IReadOnlyList<AiLyricsModelDescriptor> Legacy { get; } =
        Array.AsReadOnly(new[] { PreviousPlain, PreviousLargePlain, Standard, Compact });

    public static AiLyricsModelDescriptor? PreviousFor(string? selected) =>
        selected == ExperimentalPlain.Id ? PreviousPlain : selected == ExperimentalLargePlain.Id ? PreviousLargePlain : null;

    public static string UpgradeSelection(string? id) =>
        id == PreviousLargePlain.Id || id == ExperimentalLargePlain.Id ? ExperimentalLargePlain.Id : ExperimentalPlain.Id;

    public static bool IsPrevious(AiLyricsModelDescriptor? model) => model == PreviousPlain || model == PreviousLargePlain;
    public static bool IsLarge(AiLyricsModelDescriptor model) => model == ExperimentalLargePlain || model == PreviousLargePlain;
    public static bool IsLargeHash(string? hash) => string.Equals(hash, ExperimentalLargePlain.Sha256, StringComparison.OrdinalIgnoreCase)
        || string.Equals(hash, PreviousLargePlain.Sha256, StringComparison.OrdinalIgnoreCase);
    public static bool IsSmallHash(string? hash) => string.Equals(hash, ExperimentalPlain.Sha256, StringComparison.OrdinalIgnoreCase)
        || string.Equals(hash, PreviousPlain.Sha256, StringComparison.OrdinalIgnoreCase);

    public static AiLyricsModelDescriptor? Find(string id) => FindSelectable(id) ?? Legacy.FirstOrDefault(model => model.Id == id);
    public static AiLyricsModelDescriptor? FindSelectable(string id) => All.FirstOrDefault(model => model.Id == id);
    public static AiLyricsModelDescriptor? FindSelectableByHash(string? sha256) =>
        All.FirstOrDefault(model => string.Equals(model.Sha256, sha256, StringComparison.OrdinalIgnoreCase));

    // Inspection-only Q4/IQ3 files are never accepted by the resident worker.
    public static AiLyricsModelDescriptor? FindRunnable(string id) => id == PreviousPlain.Id ? PreviousPlain :
        id == PreviousLargePlain.Id ? PreviousLargePlain : FindSelectable(id);
    public static AiLyricsModelDescriptor? FindRunnableByHash(string? sha256) =>
        string.Equals(sha256, PreviousPlain.Sha256, StringComparison.OrdinalIgnoreCase) ? PreviousPlain :
        string.Equals(sha256, PreviousLargePlain.Sha256, StringComparison.OrdinalIgnoreCase) ? PreviousLargePlain :
        FindSelectableByHash(sha256);
}
