using System.Globalization;

namespace AbtSim;

// Gli indici possono avere buchi. La chiave stabile della TAP è il suo numero,
// mai la posizione occupata nell'inventario ricevuto dal servizio del bridge.
internal static class TapPool
{
    internal const int Maximum=9999;
    internal const int LegacySockets=25;
    internal static string Name(int number)=>"ABTSimTAP"+number.ToString("D2",CultureInfo.InvariantCulture);

    internal static int Number(string name) =>
        name.Length is >=11 and <=13 && name.StartsWith("ABTSimTAP",StringComparison.Ordinal) &&
        int.TryParse(name.AsSpan(9),NumberStyles.None,CultureInfo.InvariantCulture,out int n) &&
        n is >=1 and <=Maximum && Name(n)==name ? n : 0;

    internal static int Next(IEnumerable<int> occupied,Func<string,bool> exists)
    {
        var known=occupied.ToHashSet();
        for(int n=1;n<=Maximum;n++)
            if(!known.Contains(n)&&!exists(Name(n)))return n;
        return 0;
    }
}
