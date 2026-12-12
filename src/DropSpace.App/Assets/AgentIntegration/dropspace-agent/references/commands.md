# Discover and execute

Run the helper with `-Action Catalog`, your `-BindingId` and the invitation's `-EndpointFile`. It returns:

```json
{
  "protocolVersion": 1,
  "commands": [
    {
      "name": "<command-id>",
      "description": "<operation meaning>",
      "parameters": {"type": "object", "properties": {}},
      "mutates": false
    }
  ]
}
```

Use the live catalog to fill these placeholders for the current app version and enabled features.

Execute a selected command using `-Action Execute`, with one UTF-8 JSON object on stdin:

```json
{"command":"<exact catalog name>","arguments":{} }
```

Populate `arguments` from that command's JSON Schema. Result objects arrive as `{"result": ...}`. Failures return `{"error":{"code":"...","message":"..."}}` and a nonzero process exit code. The helper sends each request once. Pass file paths and content as JSON values.

Useful failure categories:

| Code | Next step |
| --- | --- |
| `not_paired` | Use the one-time invitation to pair this binding |
| `unauthorized`, `revoked` | Get a new invitation for this connection from the app |
| `app_unavailable`, `connection_failed` | Start/check the app, then inspect state before repeating a mutation |
| `unknown_command`, `invalid_request` | Refresh the catalog and correct the request |
| `timeout`, `busy` | Inspect the current task state; retry only when its result is known |

## HTTP contract for other local clients

Read `endpoint.json`: `{"protocolVersion":1,"endpoint":"http://127.0.0.1:<port>","processId":123}`. Accept only an explicit `127.0.0.1` HTTP address with no userinfo, path, query or fragment. Connect directly to that endpoint with redirects and proxies disabled. Routes are:

| Route | Request and response |
| --- | --- |
| `GET /v1/health` | Unauthenticated `{"protocolVersion":1,"status":"ready"}` |
| `POST /v1/pair` | `{bindingId,pairingKey}` → `{bindingId,bearerToken,protocolVersion:1}` |
| `GET /v1/catalog` | Authenticated command catalog |
| `POST /v1/execute` | `{command,arguments}` → `{result}` |

Authenticated requests use `Authorization: Bearer <opaque token>`. Direct HTTP callers must protect the returned credential themselves; prefer the bundled helper for Windows DPAPI storage. The backend rejects browser-origin headers, supports no CORS, limits request JSON to 1 MiB and permits four concurrent operations with a 30-second deadline. Errors from the app are `{error:{code}}`; the helper adds a safe explanatory message. Binding removal invalidates every subsequent authenticated request and cancels its active operations.
