using System.Security.Cryptography;
using System.Text;

namespace AbtSim;

// Il segreto di installazione arriva da systemd. Il disco della AS, il progetto
// e il pacchetto del simulatore non contengono le credenziali dell'Helper.
internal static class SimulatorVault
{
    const int Version = 1, TagSize = 16, NonceSize = 12;
    const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    sealed record Entry(int Version, byte[] Nonce, byte[] Tag, byte[] Ciphertext);

    static string EntryPath(string imageId)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        if (imageId.Length != 64 || !imageId.All(char.IsAsciiHexDigit)) throw new InvalidDataException();
        string dir = Path.Combine(Local.Root, "Vault");
        var folder = Directory.CreateDirectory(dir, OwnerOnly);
        if (folder.LinkTarget != null || File.GetUnixFileMode(dir) != OwnerOnly) throw new InvalidDataException();
        return Path.Combine(dir, imageId + ".json");
    }

    static AesGcm Open()
    {
        string? dir = Environment.GetEnvironmentVariable("CREDENTIALS_DIRECTORY");
        if (string.IsNullOrEmpty(dir) || !Path.IsPathFullyQualified(dir)) throw new InvalidDataException();
        var secret = File.ReadAllBytes(Path.Combine(dir, "simulator-vault"));
        try {
            if (secret.Length != 32) throw new InvalidDataException();
            return new AesGcm(secret, TagSize);
        } finally { CryptographicOperations.ZeroMemory(secret); }
    }

    // Impedisce di riutilizzare una voce rinominandola con l'hash di un'altra base.
    static byte[] Context(string imageId) => Encoding.ASCII.GetBytes("abt-sim/base/v1/" + imageId);

    internal static string Load(string imageId)
    {
        string path = EntryPath(imageId);
        var file = new FileInfo(path);
        if (file.Exists && file.Length > 8192) throw new InvalidDataException();
        var entry = PrivateSettings.Load<Entry>(path);
        if (entry == null) return "";
        if (entry.Version != Version || entry.Nonce?.Length != NonceSize || entry.Tag?.Length != TagSize ||
            entry.Ciphertext is not { Length: > 0 and <= 2560 }) throw new InvalidDataException();

        using var cipher = Open();
        byte[] plain = new byte[entry.Ciphertext.Length];
        try {
            cipher.Decrypt(entry.Nonce, entry.Ciphertext, entry.Tag, plain, Context(imageId));
            return Encoding.UTF8.GetString(plain);
        } finally { CryptographicOperations.ZeroMemory(plain); }
    }

    internal static void Save(string imageId, string value)
    {
        string path = EntryPath(imageId);
        if (value.Length == 0) {
            File.Delete(path);
            return;
        }

        using var cipher = Open();
        byte[] plain = Encoding.UTF8.GetBytes(value);
        try {
            var entry = new Entry(Version, RandomNumberGenerator.GetBytes(NonceSize),
                                  new byte[TagSize], new byte[plain.Length]);
            cipher.Encrypt(entry.Nonce, plain, entry.Ciphertext, entry.Tag, Context(imageId));
            PrivateSettings.Save(path, entry);
        } finally { CryptographicOperations.ZeroMemory(plain); }
    }
}
