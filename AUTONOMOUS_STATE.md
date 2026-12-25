# Nothing evolution

## Baseline 0795895

- Scanned 195 tracked paths across the launcher, WPF app, local engines, Computer Use, packaging, tests and documentation.
- Windows Server 2022, SDK 10.0.405 Release. Restore with explicit source https://api.nuget.org/v3/index.json and run the test project with --desktop --browser --scorecard.
- Overlay exclusion returned Win32 error 8. Edge profile cleanup failed on data_0. GPU, model inference, mixed DPI and extended resource curves remain unmeasured.

## Cycle 1

- Set affinity before WPF presents layered windows on error 8. Retry transient Edge profile access failures within the existing cleanup budget.
- Release passed 124/124. A green background stayed green under a magenta overlay in DXGI samples. Clearing protection while hidden restored magenta.
- Across 500 warm 100×100 crops, GDI stayed at 22 and handles at 430. Working set rose from 87 to 106 MiB. Next check visible HUD toggles and capture allocations.

## Cycle 2

- Windows also rejected clearing affinity on a visible layered window. Retry with the HUD briefly hidden and restore it without activation.
- Release passed 124/124 including native readback after disabling and re-enabling protection on the same live HUD.
- Profile visual signatures next. The live stream currently allocates a full client bitmap for a 384-byte sample.

## Cycle 3

- Sample the DXGI buffer under its lock. Clean Release passed 126/126 including a custom grid comparison and 500 live samples (6.5 µs median, 10.2 µs p95, 320000 bytes allocated).
- Separate static 786×586 DXGI comparison after 20 warmups, 500 signatures matching full-frame pixels. GDI 22, handles 425, working set 92–93 MiB after optimization. CSV signature columns refer to this comparison.
- Next measure changing content, mixed DPI and live OCR. Inference, VRAM and COM reference counts remain unverified on this host.

## Cycle 4

- Reusing one OCR engine returned WINDOWS after a change to CAPSULE. Sparse dHash sampling missed changed pixels. Fingerprint all region rows and publish one complete cache entry keyed by window, bounds, privacy and limit.
- The shared desktop fixture captured the background instead of its label. An independent topmost OCR window passed changing text, stable references and a sensitive title transition with --ocr. Release passed 127/127.
- Separate en-US DXGI probe matched 21 changes and 21 repeats using one engine. Next address sensitive UIA values observed in snapshots and form summaries.

## Cycle 5

- Sensitive edit controls lost their classification before lazy value collection. Exclude them from value reads and mask summaries, document reads and refreshed references.
- Verified a camel-case API key ID and a normal editor relabeled as an access token. Release passed 130/130 with desktop, OCR and browser enabled.
- Next apply equivalent privacy checks to Edge form extraction and interaction.

## Cycle 6

- Edge repeated a synthetic access token under a textbox in the accessibility tree. Suppress descendants of sensitive inputs, check DOM metadata and repeat classification after focus before writing.
- Clean Release passed 135/135 including a connected tab switching to a password-manager title. Peak test working set was 332 MiB. Next measure interrupt cancellation under load.

## Cycle 7

- The 180 ms duplicate-stop cooldown suppressed cancellation across rapid restarts. Serialize guard transitions and always accept the first interrupt after BeginGuarding.
- All 500 immediate manual stops cancelled the new token. Median 0.743 ms, p95 2.347 ms, maximum 4.670 ms from manual trigger through modifier release and event dispatch queueing. Physical input, HTTP shutdown and HUD paint latency remain unmeasured.
- Release passed 136/136. Next check cancellation propagation through inference.

## Cycle 8

- Stream one synthetic token over loopback HTTP and hold the response open. The stop request cancelled the pending provider read in 2.463 ms in the combined run. This covers client cancellation without a live model.
- Tested the interrupt branch plus the privacy follow-ups through 741f436 in a separate build directory. Release passed 139/139 with 23 desktop and 17 Edge checks. Manual stop p95 was 1.504 ms across 500 restarts. Physical input to HUD latency remains unmeasured.

## Cycle 9

- A WPF dialog returned twice through UIA, once through the owner and once through its own tree. Discard owner controls intersecting a sensitive dialog before deferred reads. Mask whole-form and document reads while the dialog is visible.
- Include deferred reads, formatting and retries in SnapshotMs. With --uia-endurance all 500 changed values matched one stable reference, median 49.19 ms and p95 60.29 ms. GDI held at 66, handles fell from 976 to 941, working set from 337 to 312 MiB and private memory from 216 to 195 MiB.
- Release passed 139/139 on dad7cd6 plus these changes. The two privacy follow-up checks from 741f436 were exercised separately in cycle 8. Direct COM reference counts and GPU memory remain unmeasured.

## Cycle 10

- Move the historical 86/1 result outside the current scorecard table. Verified the totals against the individual rows in a combined build with the privacy follow-ups through 741f436.
- Release passed 141/141. UIA p95 was 54.96 ms, GDI held at 68 and handles fell from 978 to 942. Manual stop p95 was 3.427 ms. Stalled HTTP stream cancellation took 3.195 ms.

## Cycle 11

- Both extracted 2.1.0 x64 packages launched and passed checksum verification. Release passed 141/141. UIA p95 was 64.70 ms and manual stop dispatch p95 was 3.349 ms.
- The packaged CPU engine returned the correct structured answer twice with MiniCPM5-2B Q4_K_M. The second request reused 15 of 16 prompt tokens. GPU inference and live model operation through the desktop UI still need verification.

## Cycle 12

- Reproduced a negated prompt selecting a routine and a synthetic password reaching live-call history. Restricted routine selection to unique commands and applied secret masking before utterance compression.
- Retried Edge port discovery during exclusive file writes. Release passed 143/143 and the browser build passed 117/117. UIA snapshot p95 was 49.77 ms and manual stop p95 was 2.481 ms.
