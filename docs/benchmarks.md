# Benchmarks

What a lookup and a parse cost, how that changed when the matcher was rewritten in December 2026, and
how to repeat the measurements.

## Method

- BenchmarkDotNet 0.15.8, Release build, Windows 11, Intel Core Ultra 7 165H, one run at a time.
  .NET 8.0.34, 9.0.23, 10.0.16 and 11.0.1.
- Each figure is the mean over two processes of six 100 ms iterations. .NET 11 is the exception:
  BenchmarkDotNet 0.15.8 does not recognise it, so it is measured inside one process.
- A laptop's clock speed drifts, and repeat runs of the shortest lookups differed by up to 70%. Trust
  the allocations and the large ratios, and treat small differences in time as a tie.
- Both versions parsed the same list, published on 19 August 2026, with 10,248 rules.

## Lookups

`GetCookieDomain`, before and after the rewrite.

| Host | .NET 8 | .NET 9 | .NET 10 | .NET 11 | Allocated |
|---|---|---|---|---|---|
| `www.example.com` | 209 to 54 ns | 181 to 45 ns | 180 to 64 ns | 164 to 35 ns | 432 to 48 B |
| `example.com` | 141 to 29 ns | 125 to 32 ns | 119 to 26 ns | 129 to 31 ns | 280 to 0 B |
| `shop.example.co.uk` | 245 to 48 ns | 240 to 51 ns | 230 to 53 ns | 253 to 44 ns | 552 to 48 B |
| `WWW.Example.COM` | 214 to 73 ns | 217 to 81 ns | 222 to 56 ns | 190 to 75 ns | 488 to 104 B |
| `localhost` | 65 to 18 ns | 65 to 22 ns | 60 to 18 ns | 64 to 18 ns | 96 to 0 B |
| `192.168.1.1` | 50 to 21 ns | 40 to 24 ns | 37 to 21 ns | 39 to 16 ns | 72 to 0 B |
| `www.食狮.com.cn` | 999 to 1,343 ns | 1,220 to 950 ns | 958 to 918 ns | 898 to 844 ns | 760 to 512 B |
| 2,000 labels | 18.1 ms to 329 ns | 14.5 ms to 328 ns | 16.5 ms to 317 ns | 19.4 ms to 358 ns | 16.2 MB to 48 B |

The last row is why the matcher was rewritten. It used to join up to three strings for every label, so
the cost grew with the square of the length, and the length of a `Host` header is up to the client. It
now reads no further than the deepest rule in the list.

A unicode host is no faster: nearly all of its time is spent in `IdnMapping`.

## Parsing the list

Paid once at start and once for each download, always in the background when the refresh is registered.

| | .NET 8 | .NET 9 | .NET 10 | .NET 11 | Allocated |
|---|---|---|---|---|---|
| Whole list | 3.4 to 2.2 ms | 3.6 to 1.8 ms | 3.4 to 1.8 ms | 3.9 to 2.5 ms | 4.34 to 2.29 MB |

## Why the rule table is hand written

It was compared with the obvious alternative, a `Dictionary<string, ...>` looked up by span, with
everything else the same. .NET 8 has no span lookup, so there the dictionary needs a string for each
suffix it tries.

| Host | .NET 8, table | .NET 8, dictionary | .NET 10, table | .NET 10, dictionary | .NET 11, table | .NET 11, dictionary |
|---|---|---|---|---|---|---|
| `example.com` | 29 ns, 0 B | 52 ns, 80 B | 26 ns | 29 ns | 42 to 43 ns | 54 to 57 ns |
| `www.example.com` | 54 ns, 48 B | 76 ns, 184 B | 64 ns | 40 ns | 57 to 60 ns | 76 to 88 ns |
| `shop.example.co.uk` | 48 ns, 48 B | 89 ns, 224 B | 53 ns | 52 ns | 76 to 77 ns | 118 to 127 ns |

The .NET 11 figures are from two runs of each, alternating, on a slower clock than the tables above.

The table wins on .NET 8 and .NET 11. On .NET 10 the two are a tie: the 64 ns has a standard deviation
of 17 ns. If .NET 8 is dropped and a later measurement shows a tie on every runtime left, the
dictionary is less code and should replace it.

## Running them

```powershell
dotnet run --project benchmarks/TFM.PublicSuffix.Benchmarks -c Release -f net10.0 -- --filter '*'
```

Run one framework at a time, with nothing else running. The project is deliberately not in
`TFM.PublicSuffix.slnx`, so CI neither restores BenchmarkDotNet nor can be failed by an advisory
against it.
