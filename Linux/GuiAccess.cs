using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.AspNetCore.Identity;

namespace AbtSim;

// Luogo di autenticazione della GUI headless. La password impostata dal browser
// viene salvata solo come hash. Il comando passwd rimane il recupero da console.
internal sealed class GuiAccess
{
    sealed record Account(string User,string PasswordHash);
    readonly string file=Path.Combine(Local.Profile,"gui-access.json");
    readonly PasswordHasher<string> hasher=new();
    readonly string ip, fingerprint;
    readonly object gate=new();
    string revision=Guid.NewGuid().ToString("N");
    Account account;
    byte[]? accepted;

    internal GuiAccess(IPAddress address, X509Certificate2 certificate, string directory)
    {
        ip=address.ToString();
        fingerprint=certificate.GetCertHashString(HashAlgorithmName.SHA256);
        string Read(string name)=>File.ReadAllText(Path.Combine(directory,name)).TrimEnd('\r','\n');
        var saved=PrivateSettings.Load<Account>(file);
        if(saved==null){
            string username=Read("username"),password=Read("password");
            Local.Require(!string.IsNullOrWhiteSpace(password)&&!password.Any(char.IsControl),"Password GUI non valida.");
            saved=new(username,hasher.HashPassword(username,password));
        }
        Local.Require(!string.IsNullOrWhiteSpace(saved.User)&&!saved.User.Contains(':')&&!saved.User.Any(char.IsControl)&&
            !string.IsNullOrWhiteSpace(saved.PasswordHash),"Credenziali GUI non valide.");
        account=saved;
    }

    internal bool Accept(string header)
    {
        if(header.Length>4096||!header.StartsWith("Basic ",StringComparison.OrdinalIgnoreCase))return false;
        lock(gate){
            var digest=SHA256.HashData(Encoding.UTF8.GetBytes(header));
            if(accepted!=null)return CryptographicOperations.FixedTimeEquals(accepted,digest);
            string pair;
            try{pair=new UTF8Encoding(false,true).GetString(Convert.FromBase64String(header[6..]));}
            catch(Exception e) when(e is FormatException or DecoderFallbackException){return false;}
            if(!pair.StartsWith(account.User+":",StringComparison.Ordinal)||
               hasher.VerifyHashedPassword(account.User,account.PasswordHash,pair[(account.User.Length+1)..])==PasswordVerificationResult.Failed)
                return false;
            accepted=digest;
            return true;
        }
    }

    internal Answer Execute(Request req)
    {
        lock(gate){
            if(req.Op=="lanSet"){
                if(req.Revision!=revision)return new(false,null,"Credenziali modificate. Riapri il pannello della GUI.",409);
                Local.Require(req.Mode=="enabled"&&(req.DeviceId==null||req.DeviceId==ip)&&req.Number is null or 47891,
                    "La GUI headless resta attiva sull’indirizzo di gestione.");
                var user=(req.User??account.User).Trim();
                Local.Require(user.Length is >0 and <=64&&!user.Any(char.IsControl)&&!user.Contains(':'),
                    "Inserisci un nome utente valido, senza due punti.");
                string hash=account.PasswordHash;
                if(!string.IsNullOrEmpty(req.Value)){
                    Local.Require(req.Value.Length is >=8 and <=256&&!string.IsNullOrWhiteSpace(req.Value)&&!req.Value.Any(char.IsControl),
                        "Inserisci una password da 8 a 256 caratteri.");
                    hash=hasher.HashPassword(user,req.Value);
                }
                var next=new Account(user,hash);
                PrivateSettings.Save(file,next);
                account=next;
                accepted=null;
                revision=Guid.NewGuid().ToString("N");
            }
            return new(true,new{enabled=true,active=true,ip,port=47891,account.User,configured=true,
                addresses=new[]{ip},revision,url=$"https://{ip}:47891/",fingerprint});
        }
    }
}
