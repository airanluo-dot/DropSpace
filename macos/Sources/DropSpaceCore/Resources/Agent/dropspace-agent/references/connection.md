# Local connection

Open DropSpace and keep it running. Each agent has a binding created by the user in Settings → Agent connections. A setup prompt identifies the app's Contents/Helpers/DropSpaceAgentClient executable, binding ID and endpoint file. Use these exact locations as separate process arguments. Use the same binding for subsequent requests.

1. Run the helper with action `pair` and the options from the prompt. Send the provided JSON through UTF-8 standard input once, then close stdin. A pairing key expires after 30 minutes. The helper stores the credential in Keychain.
2. Run `status` using the same options. The authorized result confirms a successful connection.
3. If the user wants MCP, the paired row offers **Copy MCP config**. The helper's `mcp-config` action emits the same local stdio server configuration without credentials. Merge only the `mcpServers.dropspace` entry and preserve the client's other servers. Use the returned command and argument array as written. The `mcp` process handles newline-delimited JSON-RPC. Keep this configuration local to the trusted client. A process acting as the same macOS user may be able to invoke the authorized helper.

Run the helper with `--help` for syntax and `--version` for the installed version. The normal options are `--binding-id <UUID> --endpoint-file <absolute path>`. If authorization is missing or revoked, return to Agent connections for a new pairing. Keep discovery and authentication inside the native helper.
