# Testing the Bib Dedupe solution

The MSTest suite under `tests/Clc.BibDedupe.Web.Tests` exercises the web application.

## Prerequisites

1. Install the current .NET 10 SDK. For a local installation use the official install script:
   ```bash
   curl -L https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh
   bash /tmp/dotnet-install.sh --channel 10.0 --install-dir "$HOME/dotnet"
   export PATH="$HOME/dotnet:$PATH"
   ```
2. Check `dotnet --version` and `dotnet --list-runtimes` for .NET 10 and ASP.NET Core 10.

## Running the Tests

The unit tests run independently of SQL Server.

```bash
dotnet restore src/Clc.BibDedupe.sln --force --no-http-cache
dotnet build src/Clc.BibDedupe.sln -c Release --no-restore
dotnet test src/Clc.BibDedupe.sln -c Release --no-build --filter 'TestCategory!=SqlIntegration'
dotnet build tests/Browser -c Release
dotnet package list --project src/Clc.BibDedupe.sln --include-transitive --vulnerable
dotnet package list --project tests/Browser/Browser.csproj --include-transitive --vulnerable
dotnet package list --project src/Clc.BibDedupe.sln --include-transitive --deprecated
dotnet package list --project tests/Browser/Browser.csproj --include-transitive --deprecated
```

An unfiltered run reports the SQL tests as skipped when the SQL test environment variables are unset.

VSTest runs the suite with Microsoft.NET.Test.Sdk 18.13.0 and the MSTest 4.5.3 adapter and framework. To collect coverage with coverlet.collector 6.0.4, append `--collect "XPlat Code Coverage"` to the `dotnet test` command. FluentAssertions stays on 8.7.1 because 8.12.0 generates agent files in the checkout during builds.

## Pair List and Review browser tests

The browser suite uses Chromium and Firefox for navigation, keyboard input and layout measurements.
Its loopback-only MVC host uses the application's compiled views, controllers, session stores and
bundled test data with a synthetic reviewer and local Bib links. No SQL, Polaris or sign-in setup is needed.

From the repository root, start the host with `dotnet run --project tests/Browser -c Release`.
In another terminal, use Node.js 22 or newer. If Playwright and both browsers are
already available, run just the loop. Otherwise install outside the checkout with PowerShell.

```powershell
$tools = Join-Path ([System.IO.Path]::GetTempPath()) 'bib-dedupe-browser'
npm install --prefix $tools playwright@1.62.1
$env:NODE_PATH = Join-Path $tools 'node_modules'
node "$tools/node_modules/playwright/cli.js" install chromium firefox
foreach ($browser in 'chromium', 'firefox') {
    $env:BROWSER = $browser
    node tests/Browser/pairs.cjs
    if ($LASTEXITCODE) { throw "Pair tests failed in $browser" }
    node tests/Browser/warnings.cjs
    if ($LASTEXITCODE) { throw "Warning tests failed in $browser" }
}
```

The host adds synthetic 001 and 856 values to the sample records and also serves the app under
`/library` to exercise PathBase. Navigation tests use loopback endpoints or intercept the
example catalog and Leap destinations in the browser context, including new tabs.
Chromium-only input checks are skipped in Firefox. Stop the host with Ctrl+C after testing.
This host does not verify real Entra sign-in or IIS hosting.

### Pending decision warnings

Run `node tests/Browser/warnings.cjs` with the same host and browser settings.
The tests use synthetic reviewers, real antiforgery-protected POSTs and browser
dialog events after keyboard input. They delay or block synchronization, block
inline JavaScript, and simulate count failures and lost write responses.
The host's `X-Test-Count-Timeout` header fails only the pending count lookup.

The badge counts all queued rows. Warnings count only the signed-in reviewer's
unsubmitted decisions. Flags and history are separate. An active batch reserves
the whole queue. Any remaining rows count again when the reservation ends.
The sample session store separates reviewers and has no reservations.

The menu always posts to `Account/CheckSignOut`. Zero signs out immediately.
Otherwise the server renders a count or explains that it could not verify the
queue. **Review decisions** cancels sign-out and opens Decisions. **Sign out
anyway** posts to `Account/SignOut` without another check. Saved decisions
remain queued. These forms work without JavaScript.

The shared inline guard uses the rendered count on every menu and confirmation
page. A positive or unavailable count protects exits immediately. Review saves
protect from the start of the request, including an uncertain outcome, until a
successful post-write read or confirmed logout.

Review and AJAX Remove require a direct HTTP 200 JSON response with `saved: true`
or `removed: true` and the requested bib IDs. Review also checks the action, mode
and navigation details. Remove returns the remaining pending count or `null`
if the count lookup failed. A JSON error on HTTP 400 or 409 reports a rejection.
An uncertain result leaves the display unchanged and links to the server-rendered
Decisions queue before retrying. The browser tests interrupt each POST both
before it reaches the server and after the server has committed it.

Only a direct JSON `submitted: true` acknowledgment clears the submitted queue
and requests an intentional reload. An ambiguous submission requires a fresh
view before retrying.

The optional `pending-decisions.js` script rechecks after load, queue changes,
focus, visibility and history restoration. Visible pages also check once a
minute for missed updates or released reservations. BroadcastChannel carries
only an invalidation scoped to the application path, including when the
anonymous landing page loads after sign-out. Each tab reads its own uncached
count. A direct 401 retires the warning. Redirects and temporary errors retain
the last known state. Tabs can disagree until the next successful check.

Mark same-tab application links and forms with `data-app-nav`. Scripted
navigation dispatches `app-navigation` with the destination URL. Only known
routes inside the application base qualify. The guard exempts a single
navigation, including an intentional sign-out or successful submission reload.
Cancelled actions and same-document fragments leave the next exit protected.

[Native warnings](https://developer.mozilla.org/en-US/docs/Web/API/Window/beforeunload_event)
require the inline script, browser support and usually prior interaction.
The browser chooses the wording and may prompt on refresh, Back, Forward or
address-bar navigation. Mobile and OS termination may skip the event entirely.
Firefox may exclude protected pages from its back-forward cache.

Review again uses the confirmed pair's ordered Bib IDs, even when review
started at `/review` and another tab has changed the Pair List filters.
The tests cover both application paths, bookmarked fragments, and saving
a revised decision. The host's `X-Test-Missing-Catalog` header simulates
catalog details disappearing before the queued pair is reopened.

### MARC comparison rules and coverage

Run `node --test tests/Browser/marc.test.cjs` without a browser or server for the matching
rules. The browser suite also sends `X-Test-Comparison` to the loopback fixture to exercise
both orientations, long fields, links, repeated notes, placeholders and hidden panes.

Compare the [original occurrence order](Browser/marc-before.png) with the
[aligned result](Browser/marc-after.png) in the synthetic fixture. Both ISBNs and
`SHARED` line up, `ORDER` has two changed notes on the left and one on the right,
and each `TIE` faces a blank.

- The leader comes first, then tags in order. Within a tag, identical rendered values
  (control fields and leader) or both indicators and the ordered sequence of code/value
  pairs match first. The first copy matches the first copy, and so on. Link markup,
  attributes and styles are ignored. The comparison adds no text normalization.
- Only two repeatable tags support near matches. [020](https://www.loc.gov/marc/bibliographic/bd020.html)
  requires the same ISBN (`$a`). [037](https://www.loc.gov/marc/bibliographic/bd037.html)
  requires the same stock number (`$a`) and source (`$b`). Each key part must occur once
  and contain nonblank text. Indicators must agree. Each remaining key must occur just
  once per side. Different ISBNs, suppliers and ambiguous candidates face blanks.
- When both records have exactly one occurrence, the leader, 001, 003, 005, 008, 010,
  040, 100, 110, 111, 130, 240, 245 and 263 also align by their nonrepeatable role.
  All other tags require exact matches, including repeatable 006, 007, 043 and 856.
- Left fields keep their order within each tag. As each pair is displayed, any still
  pending right-only rows preceding its right field are shown first. The remaining
  right-only rows follow in order. Reversing the panes can change display order but
  preserves the same correspondences.
- For paired data fields, identical code/value occurrences cancel one for one regardless
  of position. The remaining parts get dashed outlines on the sides where they exist.
  Reordering alone does not mark unchanged values or imply a pairing of changed notes.
- Tab reaches a paired row through its links or, if there are none, the row itself.
  Hover and focus independently outline both rows. When they identify different pairs,
  both pairs stay visible until their respective interaction ends.

## SQL Server integration tests

The `SqlIntegration` tests cover queue locking and writes through Dapper, batch execution and recovery, Hangfire's SQL Server storage and workers, and fresh and existing database upgrades. Use a fresh SQL Server 2022 container bound to loopback. The tests create and drop uniquely named databases and use synthetic bibliographic data. Install `sqlcmd` on the host and put it on `PATH` for the migration tests. The container uses UTC. Run from a host in a different local time zone to exercise the recovery timestamp mismatch. An Eastern time zone that observes daylight saving also exercises both offsets in the repeated hour through the SQL-backed notification tests.

Run this block in PowerShell 7. It gives SQL Server two minutes to accept an authenticated `SELECT 1` against `master` using the container's bundled `sqlcmd`.

```powershell
& {
    # Check native exit codes explicitly so startup failures can be retried.
    $PSNativeCommandUseErrorActionPreference = $false
    $container = 'bib-dedupe-tests-' + [guid]::NewGuid().ToString('N')
    $containerId = $null
    $env:MSSQL_SA_PASSWORD = 'Aa1!' + [guid]::NewGuid().ToString('N')

    try {
        $containerId = docker run --rm --detach --name $container --publish '127.0.0.1::1433' `
            --env ACCEPT_EULA=Y --env TZ=Etc/UTC --env MSSQL_SA_PASSWORD mcr.microsoft.com/mssql/server:2022-latest
        if ($LASTEXITCODE -ne 0) { throw 'Could not start the SQL Server test container.' }

        $timer = [Diagnostics.Stopwatch]::StartNew()
        do {
            docker exec $container sh -c 'SQLCMDPASSWORD=$MSSQL_SA_PASSWORD exec /opt/mssql-tools18/bin/sqlcmd -S tcp:127.0.0.1,1433 -U sa -d master -C -b -l 2 -t 2 -Q ''SELECT 1''' *> $null
            $ready = $LASTEXITCODE -eq 0
            if (-not $ready) { Start-Sleep -Seconds 1 }
        } until ($ready -or $timer.Elapsed.TotalSeconds -ge 120)

        if (-not $ready) { throw 'SQL Server readiness timed out waiting for an authenticated SELECT 1 against master.' }

        $port = docker port $container 1433/tcp
        if ($LASTEXITCODE -ne 0 -or $port -notmatch '^127\.0\.0\.1:\d+$') { throw 'Could not find the SQL Server loopback port.' }
        $env:BIB_DEDUPE_TEST_SQL_PORT = ($port -split ':')[-1]
        $env:BIB_DEDUPE_TEST_SQL_PASSWORD = $env:MSSQL_SA_PASSWORD
        dotnet test src/Clc.BibDedupe.sln -c Release --filter 'TestCategory=SqlIntegration'
        if ($LASTEXITCODE -ne 0) { throw 'SQL integration tests failed.' }
    } finally {
        Remove-Item Env:MSSQL_SA_PASSWORD, Env:BIB_DEDUPE_TEST_SQL_PORT, Env:BIB_DEDUPE_TEST_SQL_PASSWORD -ErrorAction SilentlyContinue
        if ($containerId) { docker stop $container | Out-Null }
    }
}
```

