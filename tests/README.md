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

## SQL Server integration tests

The `SqlIntegration` tests exercise the decision queue writes and conflict queries through Dapper and SQL Server. Each case creates and drops its own database with a synthetic `DecisionQueue` table. Use a fresh SQL Server 2022 container bound to loopback.

```powershell
$container = 'bib-dedupe-tests-' + [guid]::NewGuid().ToString('N')
$env:MSSQL_SA_PASSWORD = 'Aa1!' + [guid]::NewGuid().ToString('N')
docker run --rm --detach --name $container --publish '127.0.0.1::1433' `
    --env ACCEPT_EULA=Y --env MSSQL_SA_PASSWORD mcr.microsoft.com/mssql/server:2022-latest
docker logs --follow $container
```

After SQL Server reports it is ready for client connections, press Ctrl+C to exit the log view. Run the tests and stop the container when finished.

```powershell
try {
    $env:BIB_DEDUPE_TEST_SQL_PORT = ((docker port $container 1433/tcp) -split ':')[-1]
    $env:BIB_DEDUPE_TEST_SQL_PASSWORD = $env:MSSQL_SA_PASSWORD
    dotnet test src/Clc.BibDedupe.sln --filter 'TestCategory=SqlIntegration'
} finally {
    docker stop $container
    Remove-Item Env:MSSQL_SA_PASSWORD, Env:BIB_DEDUPE_TEST_SQL_PORT, Env:BIB_DEDUPE_TEST_SQL_PASSWORD
}
```

