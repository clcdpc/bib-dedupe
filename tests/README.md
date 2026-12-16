# Testing the Bib Dedupe solution

The MSTest suite under `tests/Clc.BibDedupe.Web.Tests` exercises the web application.

## Prerequisites

1. Install the .NET SDK (8.0 or later). In restricted environments you can use the official install script:
   ```bash
   curl -L https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh
   bash /tmp/dotnet-install.sh --channel 8.0 --install-dir "$HOME/dotnet"
   export PATH="$HOME/dotnet:$PATH"
   ```
2. Restore dependencies (handled automatically by `dotnet test`).

## Running the Tests

The unit tests run independently of SQL Server.

```bash
dotnet test src/Clc.BibDedupe.sln --filter 'TestCategory!=SqlIntegration'
```

An unfiltered run reports the SQL tests as skipped when the SQL test environment variables are unset.

## Pair List and Review browser tests

The optional browser suite uses Chromium for real navigation, keyboard input and layout measurements.
Its loopback-only MVC host uses the application's compiled views, controllers, session stores and
bundled test data with a synthetic reviewer and local Bib links. No SQL, Polaris or sign-in setup is needed.

From the repository root, start the host with `dotnet run --project tests/Browser`.
In another terminal, use Node.js 22 or newer and Playwright with Chromium. If Playwright is
already available to Node, only the last command is needed. Otherwise install it outside the
checkout, for example in PowerShell:

```powershell
$tools = Join-Path ([System.IO.Path]::GetTempPath()) 'bib-dedupe-browser'
npm install --prefix $tools playwright@1.62.1
$env:NODE_PATH = Join-Path $tools 'node_modules'
node "$tools/node_modules/playwright/cli.js" install chromium
node tests/Browser/pairs.cjs
```

The host adds synthetic 001 and 856 values to the sample records and also serves the app under
`/library` to exercise PathBase. Navigation tests use loopback endpoints or intercept the
example catalog and Leap destinations in the browser context, including new tabs.
To run the same checks in Firefox, install it with the Playwright CLI and set
`$env:BROWSER = 'firefox'` before running the Node command. The touch test uses Chromium's
DevTools Protocol and is skipped in Firefox. Stop the host with Ctrl+C after testing.

### Pending decision warnings

Run `node tests/Browser/warnings.cjs` with the same host and browser settings.
The fixture signs out through the application's antiforgery-protected POST and uses
a test-only identity on the next login. The tests use real keyboard input and browser
dialog events for close and reload. They also delay or block the warning script,
interrupt initialization and exercise failed synchronization after real queue writes.
The synthetic submission fixture can keep a started batch visible on the next page.

The menu badge counts all queue rows. The warning counts only the signed-in reviewer's
unsubmitted rows. A reservation covers the entire queue until the batch completes or
fails. Any remaining rows then count again. Flags and batch history are separate.
The sample-data session store partitions its queue by reviewer and has no reservations.

The menu posts to `Account/CheckSignOut` before initialization or when the script
is unavailable. The server checks the signed-in reviewer's pending count. An empty
queue signs out immediately. Otherwise a standalone page offers Review decisions
and Sign out anyway. Only the latter posts to `Account/SignOut`. Both forms use
antiforgery tokens. The enhanced flow offers the same choices in the existing modal.
Even if the browser just read zero, its POST goes to `CheckSignOut`. If the server
finds pending decisions, it returns the count for the modal and keeps the session open.
If the pending lookup fails, both paths explain that the queue could not be verified
and offer the same choices. Explicit sign-out does not repeat the lookup.

Review and the shared layout start with a server count or an explicit unavailable
state. A failed lookup leaves the ordinary Decisions badge intact. The browser host's
`X-Test-Count-Timeout` header fails only this lookup. The warning script subscribes
to changes and immediately rechecks for missed changes, even during parsing. Review saves,
AJAX removals and submissions dispatch a cancelable `decision-start` before sending.
This cancels an outstanding sign-out check. The inline form guard prevents sign-out
during a write and declines writes during an enhanced sign-out POST. A native form
submission can stop without a cancellation event. The fallback filters rapid repeat
clicks but relies on the server check and leaves queue operations usable.
Each write finishes with `decision-change` and does not wait for a background refresh.
An accepted Review save protects exits immediately, even if the warning script
loads mid-save or a concurrent read finds zero. The guard tracks the save separately
from the count. If the response is lost, protection lasts until a successful
post-save count or a confirmed end of the session.
Successful AJAX removal includes the remaining executable count, so an uncontested
last removal clears the native warning immediately. Every accepted count, even a
repeat, advances the tab's observation number. If a count read during removal or
submission disagrees with the result, the tab keeps exit protection for any positive
count until a fresh read resolves the conflict. Only a direct JSON acknowledgment
with `submitted: true` publishes a submission count of zero and dispatches
`submission-reload` immediately before reloading the current document. An ambiguous
response triggers a count refresh, keeps the current document open and requires
a fresh view of Decisions before submitting again. The intentional reload uses
the same single-use cancellation checks as other navigation, independent of the
Decisions route spelling. If the removal count is unavailable, the removal still succeeds and the next
successful refresh reconciles the warning. Ordinary Remove forms
use the internal navigation policy when `decisions.js` is unavailable. The
warning script notifies other tabs through a PathBase-specific BroadcastChannel
carrying only an invalidation. Each tab
reads its own uncached count, also on focus, return to visibility, history restoration
and before sign-out. A visible tab checks once a minute for background recovery or
missed notifications. Changes can take until the next successful check to appear.
A failed preliminary GET preserves the last known state. With a last known zero,
the browser posts to `CheckSignOut` for the current result. A positive or unknown
last count still offers both sign-out choices.
A positive `CheckSignOut` response requires confirmation. If a count request overlaps
the POST, the tab protects the exit immediately and starts a new read. A fresh zero
dismisses the need for a dialog without signing out. A failed read keeps the server
count and explains the uncertainty. A cancelled attempt cannot reopen the dialog.
A direct 401 from a count or sign-out request clears the obsolete warning and dialog.
Anonymous background count requests return 401 before an interactive login challenge.
Redirects and temporary errors leave the last known state intact. A later successful
refresh uses the current reviewer's queue.
If a different tab empties the queue while the confirmation is open, the dialog
closes without signing out. After approval the client posts the form data
and antiforgery token once to SignOut. Both enhanced POST paths return an explicit
`signedOut: true` on success. The tab discards outstanding reads, clears the warning
and notifies other tabs before opening Home. Other tabs keep their own protection
until they reconcile with the server. An unexpected redirect or interrupted request
leaves the warning in place and allows the reviewer to retry. Ordinary forms still redirect.

A positive count installs the [native beforeunload warning](https://developer.mozilla.org/en-US/docs/Web/API/Window/beforeunload_event).
An unavailable initial count or an unverifiable sign-out POST also protects exits
until a successful refresh or a direct 401. The badge total never substitutes for a pending count.
Native prompts require functioning JavaScript and browser support. The browser
controls the wording, may require prior interaction, and may skip the
prompt on mobile or during OS termination. Refresh, Back, Forward and address-bar
navigation can trigger the same prompt as closing a tab. Firefox may exclude a page
with this listener from its back-forward cache. Mark same-tab application links and
forms with `data-app-nav`. Scripted navigation dispatches `app-navigation` with
the destination URL in `detail`, then navigates directly. Only recognized routes
within the app base qualify. A fragment on another document is preserved.
A same-document fragment or a cancelled navigation leaves the next exit protected.
Keep the path check in sync with the corresponding MVC routes.

Review again returns to the saved URL. A pre-existing limitation of a generic
`/review` bookmark is that it can resolve to a different pair after filters
change in another tab. The fragment tests use explicit pair URLs.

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
        dotnet test src/Clc.BibDedupe.sln --filter 'TestCategory=SqlIntegration'
        if ($LASTEXITCODE -ne 0) { throw 'SQL integration tests failed.' }
    } finally {
        Remove-Item Env:MSSQL_SA_PASSWORD, Env:BIB_DEDUPE_TEST_SQL_PORT, Env:BIB_DEDUPE_TEST_SQL_PASSWORD -ErrorAction SilentlyContinue
        if ($containerId) { docker stop $container | Out-Null }
    }
}
```

