# Live Voice Call & Working Memory

During a **Live Voice Call**, Nothing keeps consistent, start-to-end working memory of the entire task so it behaves like a collaborator sitting beside you — not a stateless command box.

## What Live Call Working Memory Remembers

`LiveCallWorkingMemory` maintains an episodic graph **strictly in RAM** for the active session:

1. **Full call timeline (start → now):** Keeps the last 40 utterances verbatim and compresses earlier user requests into short milestones so long multi-step calls never lose the original goal.
2. **Step-by-step transitions:** Records every action as `Before(Page, URL) → Action / Clicked Control → After(Page, URL, Revealed Controls)` — including **both** AI actions and **your own clicks** observed during the call.
3. **Discovered pages & key controls:** Indexes up to 16 visited pages/dialogs with up to 16 interactive buttons, tabs, and inputs seen on each page.
4. **UI Navigation Graph:** Learns edges like `Dashboard + click "Settings" ⇒ Settings (/settings) [revealed: Billing, Export CSV]`.

## Fast Recall (No More Re-Searching!)

When you say *"open Settings again"*, *"go back to Billing"*, or *"click Export CSV"*, `TryResolveKnownTarget` checks the UI Navigation Graph first:
- **Known URL hit:** Jumps straight to the exact previously visited URL in 1 hop instead of opening search.
- **Known page path hit:** Reuses the exact breadcrumb click path discovered earlier.
- **Known button hit:** Tells the agent immediately which page/dialog contains that control (for example, `"Export CSV" was seen on "Settings"`).

## Strict Privacy Separation

| Store | Scope | Storage | Purpose |
| --- | --- | --- | --- |
| **`LiveCallWorkingMemory`** | Current live call only | **RAM only** (wiped on `EndSession()`) | Start-to-end task context, clicked controls, visited pages & URLs. |
| **`AppMemoryStore`** | Across restarts | `Data\memory.json` (user-editable) | Explicit facts & app preferences (e.g., *"remember I prefer concise replies"*). |

Stale past-session turns from disk never leak into a brand-new Live Call's working memory.

## Voice Features

- **Natural barge-in:** Speak over Nothing to interrupt immediately and steer mid-task.
- **Smart VAD endpointing:** Tolerates natural pauses without cutting off slow speech while filtering fan hum and background noise.
- **Silent Label Mode:** Turn off **Speak replies aloud** to get instant floating Skydive-style labels with zero audio output.
- **Double-tap `Esc`:** Instantly interrupts any active Computer Use loop.
