using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AbtSim;

// A pack authorises content only for the two fixed module slots of this profile.
// Neither paths, offsets, guest arguments nor executable host tools come from the manifest.
internal sealed record FinRelease(string Release, string BuilderHash, string LoaderHash, string CatalogHash, string Signature)
{
    const string PublicKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEZyFCEbvsrKEb6rElj0B/9UGR/mZug0dbST71M4y3LdnGDIbvAKHCyAxSUV9YdxMqeh3idPqNv+CxIImXfi+YiA==";
    static bool Digest(string? value) => value is { Length:64 } &&
        value.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');
    internal bool Valid(string baseHash, string kernelHash)
    {
        if (Release == null || Release.Length > 20 || Signature is not {Length:88} ||
            !Regex.IsMatch(Release, @"\A[1-9][0-9]{0,3}\.(?:0|[1-9][0-9]{0,3})(?:\.(?:0|[1-9][0-9]{0,3}))?\z") ||
            !Version.TryParse(Release,out var v) || v < new Version(1,2) ||
            !Digest(baseHash) || !Digest(kernelHash) || !Digest(BuilderHash) ||
            !Digest(LoaderHash) || !Digest(CatalogHash)) return false;
        try {
            var bytes=Convert.FromBase64String(Signature);
            if (bytes.Length!=64 || Convert.ToBase64String(bytes)!=Signature) return false;
            using var key=ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(PublicKey),out _);
            var statement=string.Join("\n","ABTSim.PXG3.ModuleRelease/2","unofficial","PXG3.W100-2",
                "pxg3-arm64-v2",Release,baseHash,kernelHash,BuilderHash,LoaderHash,CatalogHash);
            return key.VerifyData(Encoding.ASCII.GetBytes(statement),bytes,HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        } catch (Exception ex) when (ex is CryptographicException or FormatException or ArgumentException) {
            return false;
        }
    }

    // Only signed public receipts. An older overlay must remain recognisable even
    // when an intervening upgrade, removal or rollback has changed the active pack.
    static string History => Path.Combine(Local.Root,"FinReleaseHistory");
    static readonly object Sync=new();
    static void SafeFolder(string dir) =>
        Local.Require((File.GetAttributes(dir) & FileAttributes.ReparsePoint)==0,
            "Percorso delle ricevute FIN non valido.");

    internal static void Remember(ExtraProfile profile)
    {
        var current=profile.Signed;
        if (current==null) return;
        Local.Require(current.Valid(profile.BaseHash,profile.KernelHash),"Firma del pack PXG3 non valida.");
        var payload=JsonSerializer.SerializeToUtf8Bytes(current);
        lock (Sync) {
            var dir=History;
            Directory.CreateDirectory(dir);
            SafeFolder(dir);
            var dest=Path.Combine(dir,Convert.ToHexString(SHA256.HashData(payload))+".json");
            if (File.Exists(dest) && Read(dest,profile)==current) return;
            var temp=Path.Combine(dir,Guid.NewGuid().ToString("N")+".tmp");
            try {
                using (var f=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None)) {
                    f.Write(payload);
                    f.Flush(true);
                }
                File.Move(temp,dest,true);
            } finally { File.Delete(temp); }
        }
    }

    static FinRelease? Read(string file,ExtraProfile profile)
    {
        try {
            var info=new FileInfo(file);
            if ((info.Attributes & (FileAttributes.ReparsePoint|FileAttributes.Device|FileAttributes.Directory))!=0 ||
                info.Length is <=0 or >2048) return null;
            using var f=File.OpenRead(file);
            if (f.Length is <=0 or >2048) return null;
            byte[] buf=new byte[(int)f.Length];
            f.ReadExactly(buf);
            if (f.ReadByte()!=-1 || Path.GetFileNameWithoutExtension(file)!=Convert.ToHexString(SHA256.HashData(buf))) return null;
            var r=JsonSerializer.Deserialize<FinRelease>(buf);
            return r!=null && r.Valid(profile.BaseHash,profile.KernelHash) ? r : null;
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    static bool Known(ExtraProfile profile, string hash, Func<FinRelease,string> select)
    {
        if (!Digest(hash)) return false;
        if (profile.Signed is {} active && active.Valid(profile.BaseHash,profile.KernelHash) && select(active)==hash) return true;
        lock(Sync) {
            var dir=History;
            if (!Directory.Exists(dir)) return false;
            SafeFolder(dir);
            foreach (var f in Directory.EnumerateFiles(dir,"*.json")) {
                var old=Read(f,profile);
                if (old!=null && select(old)==hash) return true;
            }
        }
        return false;
    }
    internal static bool KnowsLoader(ExtraProfile p,string h) => Known(p,h,r=>r.LoaderHash);
    internal static bool KnowsBuilder(ExtraProfile p,string h) => Known(p,h,r=>r.BuilderHash);
    internal static bool KnowsCatalog(ExtraProfile p,string h) => Known(p,h,r=>r.CatalogHash);
}
