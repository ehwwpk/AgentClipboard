# Contract version 2

Each successful MCP call returns a JSON object in `structuredContent` and the same compact JSON in a text block. An explicit thumbnail adds one PNG image block. Domain failures set `isError` and carry `ok:false`, `code`, `message`, `retryable` and `next`. Rejected paths and clip payloads stay out of errors.

Known optional fields accept JSON null as omission, including on a replay. Required fields must be supplied. An `invalid_argument` receipt identifies the `field` and its rule. The root object is identified by `$`. The tool schemas describe ranges, source choices and field dependencies.

## Names, storage and reads

Names accept 1–64 ASCII letters, digits, periods, underscores and hyphens, beginning with a letter or digit. They normalize to lowercase. The prefix `clip_` identifies reserved UUID-based clip IDs. A workspace groups clips inside the local vault. Clients using the same Windows account, data directory and workspace can read each other’s slots. The default workspace is `default`. Select a different group with an option such as `--workspace shared`.

`clip_save` accepts the live clipboard or one explicit source, `text`, `image_path`, `files` or `from_id`. Clipboard-only options are `after_sequence`, `wait_ms`, `expect_kind` and `require_all_supported`. A wait requires an observation. It defaults to 750 ms and accepts 0–5000 ms. `file_mode` applies to file selections. `if_current` requires a slot. Direct saves preserve the active clipboard. A slot conflict includes the competing ID when one exists. A successful ordinary replacement creates a fresh ID. `from_id` preserves the existing ID.

Use `replace:true` with a slot for an intentional one-call upsert. For a conditional update use `if_current` with the last observed clip ID. Setting both guards on the same save is invalid. The service checks an existing binding before collecting clipboard or file content, then checks again in the write transaction. A changed binding returns `previous_id` on success. In `serve --profile lite`, saving the live clipboard to a named slot always upserts. The other available lite tools stage a reference and paginate named metadata.

`clip_list` defaults to 20 named entries. With `slot`, it instead lists that name's retained versions, newest first, and accepts only `limit` and `cursor`. Each item adds `bound_at`, `unbound_at` when the binding ended, and `current`. A binding without `bound_at` was made by a 1.1.0 or earlier client and recorded when displaced. History keeps the latest 64 bindings per name and lists only clips still within retention. Restore a version with `clip_save` using `from_id` and `replace:true`. Use `prefix`, `kind`, `scope` (`named`, `history`, `all`), `limit` (1–100), `query` and `cursor`. Results order clips by creation, newest first. Prefix and kind constrain candidates before search. Nonempty queries use literal, case-insensitive matching of labels, captured plain text and file basenames. Image data and file contents stay encrypted during search. An empty page can still have a `next_cursor`. Continue with the same filters while a cursor is present. A search pass considers at most 128 candidates and stops near 8 MiB of inspected plain data, plus at most the last candidate.

`clip_read` defaults to metadata. For `view:"text"`, `offset` and `limit` count Unicode scalars. The default limit is 4096. The excerpt also fits 16 KiB of UTF-8. Follow `next_offset` when `truncated` is true. For `view:"files"`, `full_paths:true` applies to reference clips. A thumbnail may be smaller than 256 pixels to fit its encoded size limit.

For a nonempty search, `scanned` counts clips inspected on this page. `candidates` counts all remaining clips matching the metadata filters at the start of this page. `search_complete:false` means additional candidates are available using `next_cursor`, even if this page has zero matches. These counts share the page’s SQLite read transaction.

`clip_drop` on a slot removes that binding. Other aliases continue to resolve. An ID with active slots returns `slot_in_use` with its names. Drop an unbound ID to reclaim its encrypted payload. The receipt reports outstanding managed file leases. The operation preserves the live clipboard and external files.

With `purge:true` a slot drop also deletes its current clip when the last binding is removed, in the same transaction. Earlier versions retain their independent IDs and history lifetime. Existing file leases keep staged copies available to paste consumers.

`clip_deliver` writes a file or image clip into `folder`, which must be at or beneath a delivery root. `as` selects `files` or `image`. The default, `auto`, prefers files. A snapshot delivers frozen bytes, and a reference delivers each file's current bytes within the snapshot limits. An image delivery requires a plain `name` ending in `.png` and writes the retained PNG stream. With `create_folders:true`, each new directory is created from a verified parent beneath an existing delivery root. Directory handles keep the authorized path in place throughout publication. Reparse points, dot segments and the private vault are refused.

Each file is staged and flushed under a temporary name, then renamed into place. The default policy checks the batch for existing names before staging and each rename still requires a free name. A collision returns `destination_exists`. With `if_exists:"replace"`, a collision permits a second rename that swaps the directory entry while keeping the path. A failure after earlier renames includes their names in `delivered`. Staging and publication leave the live clipboard unchanged.

Each successful file receipt has `name`, `bytes`, `sha256` and `outcome`, in clip order. `created` means the rename claimed a free name. `delivered_after_collision` means the first rename encountered an occupied name and the authorized second rename succeeded. The earlier occupant could have disappeared between those operations. Contract 2 replaces the contract 1 `replaced` boolean with this outcome.

## Workspace folder permissions (2.1)

`clip_status.folders` lists the current workspace's approved names and their `import` or `deliver` permission. Named folders use `@name` and validated relative components. Names and permissions are shared by processes using the same vault and workspace. Legacy configuration and launch flags keep their existing scope.

`approve_as` on an explicit file/image save asks to approve its single existing parent folder. On delivery it asks to approve the existing absolute target folder. Windows displays the resolved local path and access mode in a confirmation dialog. Yes continues the request. No, closing the dialog, cancellation, timeout, or an unavailable desktop cannot create a grant. A refusal suppresses another prompt for that folder and mode in the same server session. Each new operation checks the grant and the folder identity. Revoking or reassigning a name invalidates old named-folder references. Snapshots remain usable.

Folder approval requires a specific directory on a fixed local drive. Drive and profile roots, protected Windows and application-data folders, startup folders, the private vault and its ancestors/descendants cannot receive new grants. Existing file-format and delivery constraints also apply. An alias lookup returns `folder_not_approved` for missing, revoked or wrong-mode names, and `folder_changed` when a bound directory was replaced. `roots list` and tool receipts disclose names and permissions; the human confirmation shows the actual path.

## Formats and destination fidelity

| Source | Stored and staged behavior |
| --- | --- |
| `CF_UNICODETEXT` | Captured text retains characters, tabs, CRLF and trailing whitespace, including an empty string. Direct text normalizes CR and LF line endings to CRLF. Embedded NUL and malformed Unicode fail validation. |
| Windows `HTML Format` | UTF-8 byte offsets and fragment bounds are checked. Valid HTML and companion text stay together. HTML is handled as inert bytes. |
| Registered PNG | The original validated PNG stream is retained. Stage offers PNG and an 8-bit BGRA `CF_DIBV5` fallback. Original hash equality applies to the captured stream. An application may decode and re-encode its paste event. |
| `CF_DIB`, `CF_DIBV5`, `CF_BITMAP` | Common 24-bit padded BGR, 32-bit BGRX and conventional BGRA bitfields convert to PNG. Orientation and straight alpha are preserved on supported variants. Unused legacy BGRX alpha becomes opaque. Fallback conversion uses 8-bit channels. Use a file snapshot for exact file bytes and color profiles. |
| `CF_HDROP` | Keeps selection order and publishes a copy drop effect, including for sources marked cut. References follow the current file at each path. Snapshots freeze content. The receiving app handles duplicate-name collisions. |
| Other data | A mixed bundle retains supported representations and reports omissions in the save receipt. Strict mode rejects unrecognized data-bearing formats. A proprietary-only copy yields `unsupported_format`. |

The primary kind orders files, image, HTML, then text. Stage `as:"auto"` offers all retained representations. Use `as:"text"`, `"html"`, `"image"` or `"files"` to narrow it. Windows may synthesize additional native formats. Compare destination file hashes, decoded RGBA or actual text to verify delivery.

## Policy and lifetime

Set launch flags directly or place a version 1 `config.json` in the private vault directory. Restart the client or watcher after editing it. `doctor --json` shows effective bounds and the number of import and delivery roots. `doctor --diagnostics --json` additionally displays local paths. [Sample configuration](../examples/config.json)

| Field | Default | Scope |
| --- | ---: | --- |
| `max_native_bytes` | 64 MiB | Retained representations and path list per clip |
| `max_pixels`, `max_decoded_bytes` | 32,000,000 pixels, 128 MiB | Image dimensions and decoded BGRA size |
| `max_native_working_bytes` | 384 MiB | Preflight working estimate for native data, generated buffers and conversion. The runtime may lower this further. |
| `max_files`, `max_snapshot_bytes` | 64, 128 MiB | Selected paths and combined frozen bytes |
| `max_vault_bytes` | 512 MiB | Global retained logical bytes. SQLite and its journal have storage overhead. |
| `max_materialization_bytes` | 512 MiB | Global reservation for materialized copies |
| `history_days`, `max_history_entries` | 7, 200 | Unnamed retention per workspace |
| `thumbnail_side`, `max_thumbnail_bytes` | 256 px, 128 KiB | Explicit preview |
| `allow_roots`, `deliver_roots` | none | Up to 64 local folders each for direct imports and snapshots, and for `clip_deliver`. `--allow-root` and `--deliver-root` add to them. |
| `record_source_app` | false | Store available clipboard-owner process name and window class with the encrypted payload. Capture, metadata and stage receipts can include an advisory `source`. |
| Direct text, read page, MCP input line | 1 MiB UTF-8, 16 KiB UTF-8, 8 MiB | Fixed tool and transport ceilings |

Use integer byte counts in the config. Per-clip and imaging settings can lower the release ceilings. Vault and materialization budgets can be increased up to 8 GiB each. Alias, retry-receipt and clip-count ceilings also bound metadata growth. Workspace mutations reclaim expired records, then evict that workspace's oldest eligible history when necessary. Named and other-workspace content can fill the vault.

Snapshot materializations live in private lease directories with one subdirectory per item. Files are plaintext while leased. Restaging verifies prior bytes or prepares a fresh copy. Cleanup runs during snapshot staging. Reclamation requires both expiry and evidence from the originating station that its clipboard released the files. Unknown or inaccessible stations defer cleanup. Permanently retired stations can leave copies for intentional manual cleanup once every consumer has finished.

Windows may supply an 8.3 DOS spelling for part of a local path. File imports recognize the filesystem-reported alternate names of trusted directory components and verify the resulting file handle against the allowed root.

The foreground watcher uses Windows clipboard-format notifications. History-exclusion markers block persistence before accessing source payloads. A separate cloud prohibition is retained. Staging writes history/cloud opt-outs before any content. Use a saved ID to alias a staged item.

Slot history lives in an additional table that references clips with cascading deletes. The schema version stays 1, so earlier releases can keep sharing the vault. The SQLite vault enables write-ahead logging for both new and existing vaults. Connections use `synchronous=NORMAL`. Readers can continue paging while another process saves. SQLite serializes writers. A power loss can discard a recent committed transaction under this durability setting.

## Recovery

| Result | Agent action |
| --- | --- |
| `clipboard_unchanged`, `wrong_kind` | Check source focus and selection. Observe a fresh sequence, Copy again, and verify the receipt. |
| `stale_sequence`, `sequence_conflict`, `sequence_unavailable` | Refresh status on this desktop and reassess the intended overwrite. Tokens last up to two minutes. |
| `slot_conflict`, `slot_in_use` | Read the binding. Choose a different name or use a deliberate `if_current` update. Detach each active name before dropping its ID. |
| `source_missing`, `source_unavailable` | Restore the file, capture a new reference or freeze temporary sources as snapshots. |
| `import_root_required`, `path_denied` | Choose an ordinary local file inside a trusted folder. Restart with `--allow-root` when needed. |
| `deliver_root_required`, `folder_missing` | Configure a delivery root, then deliver at or beneath it. Pass `create_folders:true` for missing subfolders. |
| `destination_exists`, `name_collision` | Deliver with `if_exists:"replace"` or to another folder. Save same-named files as separate clips. |
| `protected_clip` | Respect the source's privacy setting. Select a permitted source or alias an existing saved capture. |
| `quota_exceeded`, `disk_full` | Inspect usage, detach and drop expendable data, free local space, or adjust the launch policy. |
| `clipboard_busy`, `storage_busy`, `server_busy` | Let the competing operation finish. Retry a save with its original request ID. |
| `clipboard_write_incomplete` | The OS clipboard changed. Inspect the published formats and deliberately stage again before pasting. |
| Unavailable desktop or wrong receiver | Use the same Windows logon and desktop for both programs. Run the two-way pairing check. Use the destination's upload field if it accepts only uploads. |

Native writes have no rollback after clearing. Staging checks the guard under the clipboard open used for publication. A delayed-rendering source can block a Windows read beyond the observation timeout. The format worker and metadata handlers run independently. Successfully staged eager data survives the writer's exit.

