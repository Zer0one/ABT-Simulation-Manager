using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace AbtSim;

// Un certificato per indirizzo della GUI. Cambiare porta o tornare a un IP
// già configurato conserva l'impronta finché il certificato è valido.
internal static class LanCertificate
{
    static readonly object Gate=new();

    internal static X509Certificate2 Open(string directory,IPAddress ip)
    {
        try{
            var file=Path.Combine(directory,"gui-https-"+Convert.ToHexString(ip.GetAddressBytes())+".dpapi");
            lock(Gate){
                var previous=ProfileFiles.Load<byte[]>(file);
                if(previous!=null){
                    var certificate=Import(previous);
                    try{
                        if(certificate.NotAfter.ToUniversalTime()>DateTime.UtcNow){
                            Local.Require(certificate.HasPrivateKey&&certificate.NotBefore.ToUniversalTime()<=DateTime.UtcNow&&
                                certificate.MatchesHostname(ip.ToString(),allowWildcards:false,allowCommonName:false),
                                "Certificato della GUI LAN non valido per questo IP. Verifica il profilo e la data di Windows.");
                            return certificate;
                        }
                    }catch{certificate.Dispose();throw;}
                    certificate.Dispose();
                }
                return Create(file,ip);
            }
        }catch(Exception e) when(e is CryptographicException or IOException or UnauthorizedAccessException or JsonException or InvalidDataException){
            throw new OperatorError("Impossibile leggere o salvare il certificato HTTPS della GUI LAN. Verifica il profilo Windows e i permessi della cartella.");
        }
    }

    static X509Certificate2 Create(string file,IPAddress ip)
    {
        using var key=RSA.Create(3072);
        var request=new CertificateRequest("CN=ABTSimGui",key,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        var names=new SubjectAlternativeNameBuilder();
        names.AddIpAddress(ip);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false,false,0,true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature,true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection{new("1.3.6.1.5.5.7.3.1")},true));
        var now=DateTimeOffset.UtcNow;
        using var generated=request.CreateSelfSigned(now.AddMinutes(-5),now.AddYears(1));
        return Import(generated.Export(X509ContentType.Pfx),file);
    }

    // Schannel usa il profilo corrente. Non si installano certificati attendibili.
    static X509Certificate2 Import(byte[] pfx,string? saveTo=null)
    {
        try{
            var certificate=new X509Certificate2(pfx,(string?)null,X509KeyStorageFlags.UserKeySet);
            try{
                if(saveTo!=null)ProfileFiles.Save(saveTo,pfx);
                return certificate;
            }catch{certificate.Dispose();throw;}
        }finally{CryptographicOperations.ZeroMemory(pfx);}
    }
}
