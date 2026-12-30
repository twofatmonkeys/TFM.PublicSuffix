# TFM.PublicSuffix

Public Suffix List parsing for ASP.NET Core. Turns a request host into the registrable domain a cookie can be scoped to - `www.example.com` becomes `example.com`, `shop.example.co.uk` becomes `example.co.uk` - from a copy of the list embedded in the assembly, with an optional background refresh.

Embedded Public Suffix List: last updated 23 December 2026, commit [`fb7b2f6`](https://github.com/publicsuffix/list/commit/fb7b2f6c14cfb03225337305b59adbc9a0fadc1e)

## Installation

```
dotnet add package TFM.PublicSuffix
```

Published to [nuget.org](https://www.nuget.org/packages/TFM.PublicSuffix) and to the private Forgejo
package registry at `git.twofatmonkeys.com` under `twofatmonkeys`.

## Requirements

- .NET 8, 9, 10 or 11
- ASP.NET Core - the package takes a `FrameworkReference` on `Microsoft.AspNetCore.App` and no `PackageReference` at all

## Quick Start

Lookups need no registration. The embedded list loads on first use.

```csharp
using TFM.PublicSuffix;

var cookieDomain = PublicSuffixList.GetCookieDomain(Request.Host.Host);

Response.Cookies.Append("session", value, new CookieOptions
{
    Domain = cookieDomain,
    Secure = cookieDomain != "localhost",
    SameSite = SameSiteMode.Lax
});
```

Register the background refresh to keep the list current:

```csharp
builder.Services.AddTFMPublicSuffix();
```

That is all the registration does. It is idempotent, so a package that depends on this one can call it as well as the host.

### The API

| Member | Returns |
|---|---|
| `GetCookieDomain(host)` | The registrable domain, falling back to the host itself. Never null - this is the one to use for a cookie |
| `GetRegistrableDomain(host)` | The registrable domain, or null where there is none: an address, a bare TLD, `co.uk`, `localhost` |
| `GetPublicSuffix(host)` | The part of the host nobody can set a cookie on |
| `IsPublicSuffix(host)` | Whether the host is itself a suffix, such as `com` or `co.uk`. Also true for a single label that is not listed, `localhost` included: the list's default rule treats an unknown top level domain as a suffix |
| `ListInfo` | The list answering right now: `Source` (embedded or downloaded), `RuleCount`, and `Published`, the date the list itself carries |

Pass the host without its port: `Request.Host.Host`, not `Request.Host.Value`. A host with a port is not a name, so `GetCookieDomain` would hand it back port and all.

A unicode host is matched as punycode but answered in the form it arrived in, so `www.食狮.com.cn` gives `食狮.com.cn` and `www.xn--85x722f.com.cn` gives `xn--85x722f.com.cn`. Unicode full stops such as `。` separate labels too, and come back as plain dots.

A host whose last label is a number is an IP address or a malformed one, never a name. This is the rule browsers use.

## Configuration

### PublicSuffixOptions

Options bind from the `TFM:PublicSuffix` configuration section:

```json
{
  "TFM": {
    "PublicSuffix": {
      "RefreshFromNetwork": false
    }
  }
}
```

or are set in code, which wins over configuration:

```csharp
builder.Services.AddTFMPublicSuffix(options =>
{
    options.RefreshFromNetwork = false;
});
```

| Property | Default | What it does |
|---|---|---|
| `RefreshFromNetwork` | `true` | Whether to refresh the list over the network at all |
| `SourceUrl` | `https://publicsuffix.org/list/public_suffix_list.dat` | Where the list is fetched from. An absolute `http` or `https` URL, for a host that may only reach an internal mirror |
| `RefreshInterval` | 24 hours | Time between refresh cycles |
| `MaxRetryWindow` | 24 hours | How long a cycle retries before giving up and waiting for the next |
| `InitialRetryInterval` | 1 minute | The wait after the first failed attempt |
| `MaxRetryInterval` | 60 minutes | The ceiling the doubling retry interval stops at, so a source that has recovered is noticed within the hour |
| `RequestTimeout` | 30 seconds | How long one fetch may take before it counts as failed |
| `MinimumRuleCount` | 1000 | The smallest rule count a download may have and still be believed. Lower it only for a mirror that serves a cut down list |
| `MinimumRuleCountRatio` | 0.8 | The share of the embedded list's size a download must reach to be believed. Lower it only for the same reason |

The defaults suit nearly everyone. A setting that cannot work, such as a zero interval or a relative URL, turns the refresh off and logs an `Error` naming it. It never stops the application, and lookups carry on from the embedded list.

## Outbound network access

**With the default options this package makes an outbound HTTPS request to `publicsuffix.org` shortly after application start, and once every 24 hours after that.** Set `RefreshFromNetwork = false` to stop it. The embedded list is a complete, working list either way - the refresh only ever makes the answers more current.

Nothing is written to disk. The downloaded list is held in memory and lost at shutdown, so a restart fetches again.

## Architecture

The list is compiled into the assembly as an embedded resource and parsed on first use. Every lookup is served from that copy from the moment the process starts, so **no request ever waits on the network**.

`AddTFMPublicSuffix()` adds a `BackgroundService` that tries to replace it with a current copy:

- It yields back to the host before doing anything, so application start is never delayed.
- On failure it retries on a doubling interval - 1, 2, 4, 8, 16, 32, 60, 60 minutes - for up to 24 hours, then waits for the next cycle.
- A conditional request carries the previous `ETag`, so an unchanged list costs a `304` and nothing else.
- A downloaded list is checked before it is trusted: it must carry the ICANN section marker, end every section it begins, hold at least `MinimumRuleCount` rules, and be at least `MinimumRuleCountRatio` of the size of the embedded copy. A captive portal page, a proxy error document and a truncated transfer all arrive as a `200` and all parse without complaint, so a status code alone is not evidence of a usable list.
- A list that passes is swapped in with a single reference assignment. Snapshots are immutable, so a lookup reads either the whole old list or the whole new one, and the read path takes no lock.

A lookup is one pass over the host, and stops at the depth of the deepest rule in the list, so a hostile `Host` header with thousands of labels costs well under a microsecond. A lower case ASCII host allocates nothing but the answer, and not even that when the host is already the answer. [docs/benchmarks.md](https://github.com/twofatmonkeys/TFM.PublicSuffix/blob/master/docs/benchmarks.md) has the measurements.

Both halves of the list are loaded, ICANN and private. Dropping the private half would be wrong for this job: nobody can set a cookie on `blogspot.com`, so `foo.blogspot.com` has to be its own registrable domain.

### Refreshing the embedded copy

A workflow downloads the list every week. When a rule has changed and the tests pass on the new list, it commits it and a new version of this package is released. To do it by hand:

```
dotnet build src/TFM.PublicSuffix -p:RefreshPublicSuffixList=true
```

This overwrites `src/TFM.PublicSuffix/Data/public_suffix_list.dat` and updates the date and commit at the top of this file. Review the diff and commit it. An ordinary build never touches the network, so two builds of the same commit always behave the same way and an offline build works.

## Verifying

- `dotnet test` runs the reference vectors published alongside the list at <https://github.com/publicsuffix/list/blob/master/tests/tests.txt>, the same suite every other implementation is held to.
- `PublicSuffixList.ListInfo` reports which list is answering and when it was published - worth exposing on a health endpoint.
- The refresher logs a cycle start and a successful swap at `Information`, every failed attempt at `Warning`, and an exhausted retry window or an unusable setting at `Error`. A failure has no other symptom, because the embedded list keeps serving correct answers, so the log is the only place it shows.

## Dependencies

| Package | Why |
|---|---|
| *(none)* | `FrameworkReference` on `Microsoft.AspNetCore.App` only |

## License

See [LICENSE.txt](LICENSE.txt). The Public Suffix List itself is distributed under the Mozilla Public License 2.0; the copy in `src/TFM.PublicSuffix/Data/` retains its original header.
