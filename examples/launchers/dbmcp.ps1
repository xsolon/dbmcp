# dbmcp launcher for Windows. It reads the connection strings you saved, which Windows encrypted with DPAPI for your
# account on this machine. It gives them to dbmcp and starts it. No file holds a password in plain text.
#
# 1. Save each connection string once. Read-Host asks for it, so it stays out of your shell history:
#      New-Item -ItemType Directory -Force "$HOME\.dbmcp" | Out-Null
#      Read-Host -AsSecureString 'app-prod connection string' | Export-Clixml "$HOME\.dbmcp\app-prod.secret.xml"
#    Only your Windows account, on this machine, can read the file back.
# 2. Name those connections in $Connections below. In the settings file they have no "ConnectionString".
# 3. Copy this script to "$HOME\.dbmcp\dbmcp.ps1" and register it with your MCP client, for example:
#      claude mcp add db -s user -- pwsh -NoProfile -ExecutionPolicy Bypass -File "$HOME\.dbmcp\dbmcp.ps1"
#    Windows PowerShell 5.1 also works. Use powershell in place of pwsh.
#
# DBMCP_HOME changes the folder that holds settings.jsonc and the .secret.xml files. It defaults to ~\.dbmcp.
# DBMCP_EXE changes the dbmcp command. It defaults to ~\.dotnet\tools\dbmcp.exe, where `dotnet tool install -g` puts it.
#
# Nothing here may write to stdout, because dbmcp's stdout carries the MCP protocol. Messages go to stderr.

$Connections = @('app-prod')   # the connections whose strings this launcher sets

$ErrorActionPreference = 'Stop'
$folder = if ($env:DBMCP_HOME) { $env:DBMCP_HOME } else { Join-Path $HOME '.dbmcp' }
$dbmcp = if ($env:DBMCP_EXE) { $env:DBMCP_EXE } else { Join-Path $HOME '.dotnet\tools\dbmcp.exe' }

foreach ($name in $Connections) {
    $file = Join-Path $folder "$name.secret.xml"
    try {
        $connectionString = [Net.NetworkCredential]::new('', (Import-Clixml $file)).Password
        [Environment]::SetEnvironmentVariable("DBMCP_Connections__${name}__ConnectionString", $connectionString, 'Process')
    }
    catch {
        # dbmcp still starts, and shows this connection as unavailable, with the reason.
        [Console]::Error.WriteLine("dbmcp launcher: can't read the connection string for '$name' from ${file}: $($_.Exception.Message)")
    }
}

& $dbmcp serve --settings (Join-Path $folder 'settings.jsonc')
exit $LASTEXITCODE
