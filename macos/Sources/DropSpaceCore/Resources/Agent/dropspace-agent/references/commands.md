# Commands

Use `catalog` with the saved binding options to read the current commands, input types and mutation flags. The command list follows the running app. MCP exposes the same list through `tools/list`.

For one request, invoke `execute` with the same options. Write a single JSON object to stdin and close the stream.

```json
{"command":"app.state","arguments":{}}
```

To open the Recent page on Mac, send `{"command":"windows.navigate","arguments":{"section":"Recent"}}`. Other section names are `Space`, `Clipboard`, `Pinned`, `Music` and `Settings`. Use the shown capitalization. Opening an item page clears previous search and filters. Relay folders are unchanged.

Check the result for operation status. Use a narrow query to verify a change. For pending confirmation, let the user finish the native dialog. If a write is interrupted, read state before deciding whether to retry. A request may already have started a background task.

Read writable preferences through `settings.get` and send the smallest required change through `settings.patch`. Relay directories use the recent commands. Enabling cross-device clipboard also enables device handoff. Disabling handoff stops clipboard sync. A single patch that explicitly enables sync while disabling handoff fails in full. Agent access, system privacy grants, player preview permissions and service credentials remain local controls. The `activities.state` command returns only DropSpace's own activity or a volume change. Third-party banner text is excluded.
