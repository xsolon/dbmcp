#!/bin/sh
# dbmcp launcher for macOS and Linux. It reads the connection strings you saved in the operating system's secret store,
# the keychain on macOS or libsecret on Linux. It gives them to dbmcp and starts it. No file holds a password.
#
# 1. Save each connection string once. Both commands ask for it, so it stays out of your shell history:
#      macOS:  security add-generic-password -s dbmcp -a app-prod -w
#      Linux:  secret-tool store --label='dbmcp app-prod' service dbmcp connection app-prod
#    On macOS, add -U to replace a string you saved before.
# 2. Name those connections in CONNECTIONS below. In the settings file they have no "ConnectionString".
# 3. Copy this script to ~/.dbmcp/dbmcp.sh, make it executable, and register it with your MCP client, for example:
#      chmod +x ~/.dbmcp/dbmcp.sh
#      claude mcp add db -s user -- ~/.dbmcp/dbmcp.sh
#
# DBMCP_HOME changes the folder that holds settings.jsonc. It defaults to ~/.dbmcp.
# DBMCP_EXE changes the dbmcp command. It defaults to ~/.dotnet/tools/dbmcp, where `dotnet tool install -g` puts it.
#
# Nothing here may write to stdout, because dbmcp's stdout carries the MCP protocol. Messages go to stderr.
set -u

CONNECTIONS="app-prod"   # the connections whose strings this launcher sets, separated by spaces

folder="${DBMCP_HOME:-$HOME/.dbmcp}"
dbmcp="${DBMCP_EXE:-$HOME/.dotnet/tools/dbmcp}"

secret() {
  case "$(uname -s)" in
    Darwin) security find-generic-password -s dbmcp -a "$1" -w ;;
    *) secret-tool lookup service dbmcp connection "$1" ;;
  esac
}

# The variables' names hold hyphens, which `export` refuses, so `env` sets them. If a string isn't saved, its variable
# stays empty. dbmcp still starts, and shows that connection as unavailable, with the reason.
set --
for name in $CONNECTIONS; do
  set -- "$@" "DBMCP_Connections__${name}__ConnectionString=$(secret "$name")"
done

exec env "$@" "$dbmcp" serve --settings "$folder/settings.jsonc"
