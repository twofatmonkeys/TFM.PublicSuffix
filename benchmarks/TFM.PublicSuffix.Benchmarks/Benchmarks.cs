using System.Reflection;
using BenchmarkDotNet.Attributes;

namespace TFM.PublicSuffix.Benchmarks;

/// <summary>One lookup per shape of host a request can carry.</summary>
public class LookupBenchmarks
{
    /// <summary>A display name, so the hostile host does not print as thousands of characters.</summary>
    public sealed record Host(string Name, string Value)
    {
        public override string ToString() => Name;
    }

    public static IEnumerable<Host> Hosts =>
    [
        new("www.example.com", "www.example.com"),
        new("example.com", "example.com"),
        new("shop.example.co.uk", "shop.example.co.uk"),
        new("WWW.Example.COM", "WWW.Example.COM"),
        new("www.食狮.com.cn", "www.食狮.com.cn"),
        new("localhost", "localhost"),
        new("192.168.1.1", "192.168.1.1"),
        new("2,000 labels", string.Concat(Enumerable.Repeat("a.", 1998)) + "example.com")
    ];

    [ParamsSource(nameof(Hosts))]
    public Host Input { get; set; } = null!;

    [GlobalSetup]
    public void Setup() => PublicSuffixList.GetCookieDomain("example.com"); //parse the list first

    [Benchmark]
    public string GetCookieDomain() => PublicSuffixList.GetCookieDomain(Input.Value);
}

/// <summary>Parsing the whole embedded list: paid once at start, and again for each download.</summary>
public class ParseBenchmarks
{
    private Func<TextReader, object> _parse = null!;
    private string _list = null!;

    [GlobalSetup]
    public void Setup()
    {
        var assembly = typeof(PublicSuffixList).Assembly;
        using var stream = assembly.GetManifestResourceStream("TFM.PublicSuffix.public_suffix_list.dat")!;
        using var reader = new StreamReader(stream);
        _list = reader.ReadToEnd();

        //Reflection rather than InternalsVisibleTo, which is reserved for test projects.
        _parse = assembly.GetType("TFM.PublicSuffix.PublicSuffixRules", throwOnError: true)!
            .GetMethod("Parse", BindingFlags.NonPublic | BindingFlags.Static)!
            .CreateDelegate<Func<TextReader, object>>();
    }

    [Benchmark]
    public object ParseList() => _parse(new StringReader(_list));
}
