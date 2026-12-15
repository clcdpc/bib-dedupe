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

