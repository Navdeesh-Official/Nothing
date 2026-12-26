# Real-Time Camera Games & Screen Watch

Inspired by live interactive overlay demos, Nothing includes a low-latency **real-time vision controller** (`RealtimeSessionController` + `RpsEngine`) for interactive games and live counting directly over your desktop.

## Supported Modes

### 1. Rock-Paper-Scissors vs. AI
Say or type:
- *"Play rock paper scissors with me"*
- *"Let's play RPS first to 5"*
- *"Play rock-paper-scissors best of 3"*

How it runs:
- Displays a sleek **center countdown stage** (`3` → `2` → `1` → `Shoot!`) and floating move tags.
- Keeps a **permanent pinned scoreboard** (`YOU` vs `AI`, round counter `R1`, Reset `↻`, Pause `⏸`, Next round, and `×` close).
- Accepts both **live camera/webcam vision** and **manual voice/text throws** (*"I threw rock"*, *"paper"*, *"scissors"*).

### 2. Two-Player Live Referee
Say or type:
- *"Referee rock paper scissors for Alex and Sam"*
- *"Judge RPS between Player 1 and Player 2 first to 5"*

Nothing watches both hands, draws floating move badges for each player, declares the round winner, and updates the permanent dual-player scoreboard automatically.

### 3. Real-Time Camera / Screen Watch & Count
Say or type:
- *"Watch my camera and count pushups"*
- *"Watch my screen and count every time a goal is scored"*

Runs a **diff-gated** vision loop so unchanged frames consume almost zero API/model calls, incrementing a live pinned counter widget whenever the target event happens.

## Camera Access Without Hardware Locks

Nothing follows a smart capture priority so it plays smoothly alongside your existing apps:
1. **Open Camera window first:** If **Windows Camera**, **Photo Booth**, **OBS**, **Camo**, or **Webcam Toy** is already open, Nothing captures directly from that window via DXGI/BitBlt — zero webcam contention!
2. **In-memory webcam:** If no camera window is open, Nothing reads the webcam through the Windows camera API. If Python with `opencv-python` + `numpy` is installed, it instead starts a persistent in-memory worker (~25–55 ms frame grabs) with an offline convexity-defect hand-shape fallback for RPS.
3. **Manual fallback:** Works anytime via voice/text throws even without a webcam.

## Privacy Guarantee

All webcam and screen frames are processed strictly in RAM and discarded immediately after classification — **zero images or videos are saved to disk**. Disable webcam access anytime under **Settings → Computer Use → Advanced → Allow live webcam games & snapshots**.
