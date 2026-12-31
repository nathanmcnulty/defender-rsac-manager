# Guided starter XML fixtures

These two synthetic files were exported through the native GTK folder picker
from a local Linux x64 package of `9ba3ba66a7e61074d712784dec6d918f56c094f7`.
The package SHA-256 was
`9641d0a8fa11bf0f1f816323188b400fee9dcd1d07eaf775f6be11ff4006975b`.
The [walkthrough record](../../../docs/release-gates.md#current-source-guided-windows-starter-on-linux)
identifies the handoff manifest and the tested workflow.

The hosted parser qualification checks both XML files against their hashes
before validation. The files contain the narrowed candidate from the
synthetic walkthrough. This qualification covers XML parsing on the hosted
Defender build. Endpoint delivery and enforcement require separate evidence.
