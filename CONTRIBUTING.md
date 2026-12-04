# Contributing to AgentClipboard

For an interoperability report, include the Windows and source/receiver app versions, whether you used the same signed-in desktop, the tool arguments and the metadata receipt. Use a disposable text string, image or file that reproduces the behavior. Keep private clipboard data, document titles and local paths out of public reports.

To change a tool, update its schema and the service validation together. Use a regression test that drives the public CLI or MCP interface. Clipboard integration tests run on a private Windows window station and verify what arrived at the receiver. Build dependencies and reproducible commands are in the [developer guide](docs/development.md).

Areas where independent results would help include redirected clipboard behavior across RDP sessions, application-specific 3D copy formats, and desktop tasks where returning to the original source takes several agent actions. Reports should identify the actual receiving application and distinguish a successful stage receipt from a verified paste.
