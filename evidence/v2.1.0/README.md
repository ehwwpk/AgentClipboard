# AgentClipboard 2.1.0 verification

## Two agents, one closed source application

One Codex agent preserved an image from a headed Edge window and closed the source. The fixture removed the source image and browser profile and overwrote its private Windows clipboard with unrelated text. A fresh Codex process then had to paste the original pixels into a second Edge window. The receiver independently hashed the RGBA pixels delivered by a trusted paste event.

Both agents used `gpt-6.2-sol` with low reasoning effort. Each pair used the same generated 64 × 48 texture for both routes, with the order alternating across pairs. In the file route the sender could export the displayed PNG in one tool call, and the receiver could reopen and copy it in one call. In the slot route the sender copied the image and saved the requested name, and the receiver staged that name. Both routes used the same paste verifier. The agents had separate conversations and one task prompt each.

| Fixture-only route | Exact destination pastes | Median time | Median MCP calls | Median uncached input tokens | Median output tokens |
| --- | ---: | ---: | ---: | ---: | ---: |
| Export and reopen PNG | 3 / 3 | 18.17 s | 4 | 18,348 | 255 |
| Save and stage a named slot | 2 / 3 | 25.38 s | 5 | 30,228 | 305 |

In the failed slot trial the sender saved the correct slot. The receiver called Paste without staging, so the target received no verified image. The table includes the failed trial. For a GUI handoff, require a successful `clip_stage` receipt before Paste, then verify the destination. For assets with an easy export and known file path, the file route performed better here. [Every tool call and destination receipt](handoff.json)

The time for a handoff includes both client startups, tool discovery, model calls and GUI operations. It excludes fixture work between the agents. Uncached input and output tokens come from the CLI usage receipts. Cache warmth and concurrent workstation activity can affect the results. These trials used one Windows machine, one model and a source with a convenient export. Image bytes stayed local to the fixture.

## What changed during testing

The first three pairs verified two of three slot handoffs and all three file handoffs. One slot receiver stopped after a failed stage call. That run's log recorded tool status without its error arguments. In two follow-up pairs, a receiver tried the literal example `stone_albedo`, received `clip_not_found`, then recovered. The server instructions now tell the agent to use the exact name from its task or the saved clip ID. [First three pairs](handoff-initial.json) · [Diagnostic pairs](handoff-diagnosis.json)

With the revised instructions and the normal app catalog available, both routes verified three of three. Median time was 23.54 seconds for slots and 23.47 seconds for files. Two file-route senders also queried the host's document-session list. The fixture-only comparison disables that catalog and rejects tool calls outside the assigned fixture. An earlier smoke test also identified a browser-profile creation error in the test harness. It was corrected before these recorded comparisons. [Host-enabled trials](handoff-host.json)

## Windows release and upgrade

The public Windows ZIP is 12,478,365 bytes. Its SHA-256 is `57959d953ad328cf18ff57f45d96f1f30cb799370f0277d94e92d700f4dbf883`. The GitHub asset digest, checksum download and installer pin matched. The managed assembly in the archive matched the one used for both final benchmarks. [Release and checksum](https://github.com/ehwwpk/AgentClipboard/releases/tag/v2.1.0) · [Windows build and publication](https://github.com/ehwwpk/AgentClipboard/actions/runs/47300402786) · [Published archive verification](https://github.com/ehwwpk/AgentClipboard/actions/runs/47301516066)

The workstation release runner extracted that download into a fresh directory and passed all 13 suites, covering storage, files, folder approval, native clipboard formats, fault handling, MCP, desktop paste, portability, client discovery and runtime inventory. [Tested artifact identity](release.json)

The folder and version suite passed 23 checks, including Windows consent, separate import and delivery grants, access from a second connected server, immediate revocation for new operations and directory replacement. It used disposable local folders on a hidden desktop. Clipboard-changing suites and model benchmarks used a separate window station. [Folder checks](folders.json)

Windows PowerShell 5.1 downloaded the immutable setup script and official ZIP into a disposable installation. Codex reported 2.1.0 and Claude Code discovered all seven tools. The installer also preserved the simulated Claude Desktop configuration and installed the Ollama adapter. [Public installer receipt](public-installer.json)

The upgrade test kept a 2.0.0 MCP process running, installed 2.1.0 into the same disposable installation and connected a second process through the stable launcher. `version-check` identified the first connection as stale. The second connection reported 2.1.0 and retrieved the original slot ID and exact text. [Live upgrade receipt](live-upgrade.json)
