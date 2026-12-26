// Playable clips. Each id also works as a ?play=<id> link.
window.NOTHING_DEMOS = {
  machine: {
    machine: "Windows VM (cloud-hypervisor)",
    cpu: "Intel Xeon Platinum 8559C, 8 logical processors",
    gpu: "Virtual display, no dedicated GPU",
    ram: "32 GB",
    storage: "Red Hat VirtIO disk",
    display: "1600 × 1200 virtual display, recorded at 30 fps",
    os: "Windows Server 2022",
    profile: "Saved routines replayed locally, without model planning",
  },
  clips: [
    { id: "launch", title: "Nothing for Windows · 1 minute", src: "media/studio.mp4", poster: "media/studio.jpg" },
    { id: "form", title: "Create a guest pass", src: "media/live-form.mp4", poster: "media/live-form.jpg" },
    { id: "tasks", title: "Update a task board", src: "media/live-tasks.mp4", poster: "media/live-tasks.jpg" },
    { id: "note", title: "Write in Notepad", src: "media/live-note.mp4", poster: "media/live-note.jpg" },
    { id: "focus", title: "Start a rehearsal", src: "media/live-focus.mp4", poster: "media/live-focus.jpg" },
  ],
};
