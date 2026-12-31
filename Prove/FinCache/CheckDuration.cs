using System.IO.Compression;

namespace AbtSim;

// No VM or Manager processes. Only a private module supplied by the tester is read.
internal class OperatorError(string message) : Exception(message);
internal sealed record ExtraProfile(string Model, string BaseDisk, bool HasFinLoadModule = false, FinRelease? Signed = null);
// Legacy tests never install a signed pack. Unknown release hashes must fail closed.
internal sealed record FinRelease(string BuilderHash, string LoaderHash, string CatalogHash) {
    internal static void Remember(ExtraProfile _) => throw new NotSupportedException();
    internal static bool KnowsLoader(ExtraProfile _, string digest) => false;
    internal static bool KnowsBuilder(ExtraProfile _, string digest) => false;
    internal static bool KnowsCatalog(ExtraProfile _, string digest) => false;
}
internal static class UnofficialPack {
    internal const string Model = "PXG3.W100-2";
    internal static string Root = "";
}
internal static class Local {
    internal static void Require(bool ok, string text) { if (!ok) throw new OperatorError(text); }
    internal static string Binary(string name) => OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Siemens", "Desigo", "ABT", "VirtualDevice", "qemu", name + ".exe")
        : "/usr/bin/" + name;
}

internal static class CheckDuration {
    static void Reject(Action action) {
        try { action(); } catch (OperatorError) { return; }
        throw new Exception("Invalid module or duration accepted");
    }

    static void Main(string[] args) {
        if (args.Length != 1) throw new ArgumentException("Supply the local private finbuilder.bin path.");
        var template = File.ReadAllBytes(args[0]);
        Local.Require(FinCatalog.DefaultMinutes == 2, "Expected 120 seconds");
        Reject(() => FinCatalog.Configure(template, 0));
        Reject(() => FinCatalog.Configure(template, 1441));
        foreach (var m in new[] { 1, 2, 30, 1440 }) {
            var bytes = FinCatalog.Configure(template, m);
            Local.Require(bytes.Length == FinCatalog.ModuleLength, "Module size changed");
            if (m == 2) Local.Require(bytes.SequenceEqual(template), "Default module changed");
            else Local.Require(FinCatalog.ConfiguredMinutes(bytes) == m, "Duration did not round-trip");
            using var zip = new ZipArchive(new MemoryStream(bytes));
            string Read(string path) {
                using var reader = new StreamReader(zip.GetEntry(path)!.Open());
                return reader.ReadToEnd();
            }
            var js = Read("app/js/main.js");
            var url = "js/main.js?abt-fin=68107d7a2a32" + (m == 2 ? "" : $"-{m:D4}");
            Local.Require(js.Contains($"const lifetime = {m * 60000};") &&
                Read("app/index.html").Contains(url + "\""), "Invalid Builder configuration");
            if (m != 2) {
                var altered = (byte[])bytes.Clone();
                altered[^1] = 0x41;
                Reject(() => FinCatalog.ConfiguredMinutes(altered));
                altered = (byte[])bytes.Clone();
                altered[5000] ^= 0x55;
                Reject(() => FinCatalog.ConfiguredMinutes(altered));
            }
            Console.WriteLine($"OK {m} min, {zip.Entries.Count} entries, {bytes.Length} bytes");
        }
        template[^1] ^= 1;
        Reject(() => FinCatalog.Configure(template, 2));
        Reject(() => FinCatalog.Configure(template, 30));
        Console.WriteLine("OK invalid durations, unknown template and tampered overlay rejected");
    }
}
