# TFM.PublicSuffix

Public Suffix List parsing for ASP.NET Core. Turns a request host into the registrable domain a cookie can be scoped to - `www.example.com` becomes `example.com`, `shop.example.co.uk` becomes `example.co.uk` - from a copy of the list embedded in the assembly, with an optional background refresh.

Used by [TFM.WebSessionID](https://github.com/twofatmonkeys/TFM.WebSessionID), [TFM.GoogleTracking](https://github.com/twofatmonkeys/TFM.GoogleTracking) and [TFM.MetaTracking](https://github.com/twofatmonkeys/TFM.MetaTracking).

## The TFM Tracking packages

| Package | What it does |
|---|---|
| [TFM.PublicSuffix](https://github.com/twofatmonkeys/TFM.PublicSuffix) **(this package)** | Registrable domain and public suffix lookup, for scoping a cookie to the widest domain that will accept it |
| [TFM.Tracking.Core](https://github.com/twofatmonkeys/TFM.Tracking.Core) | The shared contract, the browser collector and the outbound queue |
| [TFM.GoogleTracking](https://github.com/twofatmonkeys/TFM.GoogleTracking) | GA4 events via the Measurement Protocol, and Google Ads conversions via the Data Manager API |
| [TFM.MatomoTracking](https://github.com/twofatmonkeys/TFM.MatomoTracking) | Matomo HTTP Tracking API - page views, events, ecommerce, goals, content impressions and site search |
| [TFM.MetaTracking](https://github.com/twofatmonkeys/TFM.MetaTracking) | Meta Conversions API events, with first-party cookie management and Meta Pixel injection |

## Installation

```
dotnet add package TFM.PublicSuffix
```

Published to [nuget.org](https://www.nuget.org/packages/TFM.PublicSuffix) and to the private Forgejo
package registry at `git.twofatmonkeys.com` under `twofatmonkeys`.

## Requirements

- .NET 8.0 or .NET 10.0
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

That is all the registration does. It is idempotent, and the TFM tracking packages call it for you.

### The API

| Member | Returns |
|---|---|
| `GetCookieDomain(host)` | The registrable domain, falling back to the host itself. Never null - this is the one to use for a cookie |
| `GetRegistrableDomain(host)` | The registrable domain, or null where there is none: an address, a bare TLD, `co.uk`, `localhost` |
| `GetPublicSuffix(host)` | The part of the host nobody can set a cookie on |
| `IsPublicSuffix(host)` | Whether the host is itself a suffix, such as `com` or `co.uk` |
| `ListInfo` | Whether the list answering right now is the embedded one or a downloaded one, and its rule count |

A unicode host is matched as punycode but answered in the form it arrived in, so `www.食狮.com.cn` gives `食狮.com.cn` and `www.xn--85x722f.com.cn` gives `xn--85x722f.com.cn`.

## Configuration

### PublicSuffixOptions

```csharp
builder.Services.AddTFMPublicSuffix(options =>
{
    options.RefreshFromNetwork = false;
});
```

| Property | Default | What it does |
|---|---|---|
| `RefreshFromNetwork` | `true` | Whether to refresh the list over the network at all |
| `SourceUrl` | `https://publicsuffix.org/list/public_suffix_list.dat` | Where the list is fetched from |
| `RefreshInterval` | 24 hours | Time between refresh cycles |
| `MaxRetryWindow` | 24 hours | How long a cycle retries before giving up and waiting for the next |
| `InitialRetryInterval` | 1 minute | The wait after the first failed attempt |
| `MaxRetryInterval` | 60 minutes | The ceiling the doubling retry interval stops at |
| `RequestTimeout` | 30 seconds | How long one fetch may take before it counts as failed |
| `MinimumRuleCount` | 1000 | The smallest rule count a download may have and still be believed |
| `MinimumRuleCountRatio` | 0.8 | The share of the embedded list's size a download must reach to be believed |

## Outbound network access

**With the default options this package makes an outbound HTTPS request to `publicsuffix.org` shortly after application start, and once every 24 hours after that.** Set `RefreshFromNetwork = false` to stop it. The embedded list is a complete, working list either way - the refresh only ever makes the answers more current.

Nothing is written to disk. The downloaded list is held in memory and lost at shutdown, so a restart fetches again.

## Architecture

The list is compiled into the assembly as an embedded resource and parsed on first use. Every lookup is served from that copy from the moment the process starts, so **no request ever waits on the network**.

`AddTFMPublicSuffix()` adds a `BackgroundService` that tries to replace it with a current copy:

- It yields back to the host before doing anything, so application start is never delayed.
- On failure it retries on a doubling interval - 1, 2, 4, 8, 16, 32, 60, 60 minutes - for up to 24 hours, then waits for the next cycle.
- A conditional request carries the previous `ETag`, so an unchanged list costs a `304` and nothing else.
- A downloaded list is checked before it is trusted: it must carry the ICANN section marker, hold at least `MinimumRuleCount` rules, and be at least `MinimumRuleCountRatio` of the size of the embedded copy. A captive portal page, a proxy error document and a truncated transfer all arrive as a `200` and all parse without complaint, so a status code alone is not evidence of a usable list.
- A list that passes is swapped in with a single reference assignment. Snapshots are immutable, so a lookup reads either the whole old list or the whole new one, and the read path takes no lock.

Both halves of the list are loaded, ICANN and private. Dropping the private half would be wrong for this job: nobody can set a cookie on `blogspot.com`, so `foo.blogspot.com` has to be its own registrable domain.

### Refreshing the embedded copy

The committed list is refreshed deliberately, not during an ordinary build:

```
dotnet build src/TFM.PublicSuffix /p:RefreshPublicSuffixList=true
```

This overwrites `src/TFM.PublicSuffix/Data/public_suffix_list.dat`. Review the diff and commit it. An ordinary build never touches the network, so two builds of the same commit always behave the same way and an offline build works.

## Verifying

- `dotnet test` runs the reference vectors published alongside the list at <https://github.com/publicsuffix/list/blob/master/tests/tests.txt>, the same suite every other implementation is held to.
- `PublicSuffixList.ListInfo` reports whether answers are coming from the embedded list or a downloaded one - worth exposing on a health endpoint.
- The refresher logs a cycle start and a successful swap at `Information`, every failed attempt at `Warning`, and an exhausted 24 hour retry window at `Error`. A failure has no other symptom, because the embedded list keeps serving correct answers, so the log is the only place it shows.

## Dependencies

| Package | Why |
|---|---|
| *(none)* | `FrameworkReference` on `Microsoft.AspNetCore.App` only |

## License

See [LICENSE.txt](LICENSE.txt). The Public Suffix List itself is distributed under the Mozilla Public License 2.0; the copy in `src/TFM.PublicSuffix/Data/` retains its original header.
