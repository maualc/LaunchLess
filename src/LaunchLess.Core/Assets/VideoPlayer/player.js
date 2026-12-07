(() => {
  "use strict";

  window.__launchlessPlayerScriptLoaded = true;

  const video = document.getElementById("video");
  let activePlaybackId = null;
  let dashPlayer = null;
  let firstFrameSent = false;
  let lastTimeSent = -1;
  let preparing = false;
  let playWhenReady = false;

  const validId = value => typeof value === "string" && /^[0-9a-f]{32}$/i.test(value);
  const post = message => {
    if (window.chrome && window.chrome.webview) window.chrome.webview.postMessage(message);
  };
  const current = () => activePlaybackId;
  const resetDashPlayer = () => {
    if (!dashPlayer) return;
    try { dashPlayer.reset(); } catch { }
    dashPlayer = null;
  };
  const isApprovedSteamManifest = value => {
    try {
      const uri = new URL(value);
      return uri.protocol === "https:" && uri.hostname === "video.akamai.steamstatic.com" && !uri.port
        && !uri.username && !uri.password && !uri.hash && uri.pathname.startsWith("/store_trailers/")
        && uri.pathname.endsWith("/dash_h264.mpd") && (!uri.search || /^\?t=\d{1,77}$/.test(uri.search));
    } catch { return false; }
  };
  const isApprovedOfflineManifest = value => {
    try {
      const uri = new URL(value);
      return uri.protocol === "https:" && uri.hostname === "launchless-media.local" && !uri.port
        && !uri.username && !uri.password && !uri.search && !uri.hash
        && /^\/offline\/[0-9a-f]{32}\/manifest\.mpd$/i.test(uri.pathname);
    } catch { return false; }
  };
  const isApprovedMicrosoftStoreManifest = value => {
    try {
      const uri = new URL(value);
      return uri.protocol === "https:" && uri.hostname === "cdn.trailers.xboxservices.com" && !uri.port
        && !uri.username && !uri.password && !uri.search && !uri.hash
        && /^\/trailers\/00000000-0000-0000-0000-000000000000\/is\/content\/microsoftassets\/[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}-AVS\.mpd$/i.test(uri.pathname);
    } catch { return false; }
  };
  const finite = value => Number.isFinite(value) && value >= 0;
  const seekable = () => {
    try { return Number.isFinite(video.duration) && video.duration > 0 && video.seekable.length > 0; }
    catch { return false; }
  };
  const snapshot = () => ({
    type: "metadata",
    playbackId: current(),
    positionSeconds: finite(video.currentTime) ? video.currentTime : 0,
    durationSeconds: finite(video.duration) ? video.duration : 0,
    volume: Number.isFinite(video.volume) ? video.volume : 1,
    muted: video.muted,
    seekable: seekable()
  });
  const state = value => post({ type: "state", playbackId: current(), state: value });
  const play = () => {
    const id = current();
    video.play().catch(() => { if (current() === id) state("paused"); });
  };
  const reportTime = () => {
    if (!current() || !finite(video.currentTime) || !finite(video.duration)) return;
    if (Math.abs(video.currentTime - lastTimeSent) < 0.22) return;
    lastTimeSent = video.currentTime;
    post({ type: "time", playbackId: current(), positionSeconds: video.currentTime, durationSeconds: video.duration,
      volume: video.volume, muted: video.muted, seekable: seekable() });
  };
  const confirmFirstFrame = () => {
    if (!current() || firstFrameSent || video.videoWidth < 1 || video.videoHeight < 1) return;
    firstFrameSent = true;
    post({ type: "firstframe", playbackId: current() });
  };
  const requestFrame = () => {
    if (!current() || firstFrameSent) return;
    if (typeof video.requestVideoFrameCallback === "function") {
      video.requestVideoFrameCallback(() => confirmFirstFrame());
    } else {
      confirmFirstFrame();
    }
  };

  video.addEventListener("loadedmetadata", () => { post(snapshot()); state("ready"); });
  video.addEventListener("durationchange", () => post(snapshot()));
  video.addEventListener("loadeddata", requestFrame);
  video.addEventListener("playing", () => { state("playing"); requestFrame(); });
  video.addEventListener("pause", () => { if (current() && !video.ended) state("paused"); });
  video.addEventListener("waiting", () => { if (current()) state("buffering"); });
  video.addEventListener("stalled", () => { if (current()) state("buffering"); });
  video.addEventListener("canplay", () => {
    if (!current()) return;
    if (playWhenReady) {
      playWhenReady = false;
      play();
    } else if (video.paused) {
      state("ready");
    }
  });
  video.addEventListener("timeupdate", reportTime);
  video.addEventListener("seeked", () => { post(snapshot()); reportTime(); });
  video.addEventListener("volumechange", () => post(snapshot()));
  video.addEventListener("ended", () => state("ended"));
  video.addEventListener("error", () => {
    if (!current()) return;
    state("failed");
    post({ type: "error", playbackId: current(), mediaErrorCode: video.error ? video.error.code : 4 });
  });
  document.addEventListener("contextmenu", event => event.preventDefault());
  window.addEventListener("beforeunload", resetDashPlayer);

  window.chrome.webview.addEventListener("message", event => {
    const command = event.data;
    if (!command || typeof command !== "object" || typeof command.type !== "string") return;
    if (command.type === "load") {
      if (!validId(command.playbackId)) return;
      activePlaybackId = "";
      resetDashPlayer();
      video.pause();
      video.removeAttribute("src");
      video.load();
      activePlaybackId = command.playbackId;
      const startedPlaybackId = activePlaybackId;
      firstFrameSent = false;
      lastTimeSent = -1;
      preparing = command.autoplay === false;
      playWhenReady = false;
      video.preload = preparing ? "auto" : "metadata";
      video.muted = typeof command.muted === "boolean" ? command.muted : false;
      video.volume = Number.isFinite(command.volume) ? Math.min(1, Math.max(0, command.volume)) : 1;
      if (typeof command.streamUri === "string") {
        if ((!isApprovedSteamManifest(command.streamUri) && !isApprovedOfflineManifest(command.streamUri)
          && !isApprovedMicrosoftStoreManifest(command.streamUri)) || !window.dashjs) {
          state("failed");
          post({ type: "error", playbackId: current(), mediaErrorCode: 4 });
          return;
        }
        try {
          dashPlayer = window.dashjs.MediaPlayer().create();
          dashPlayer.on(window.dashjs.MediaPlayer.events.ERROR, () => {
            if (current() === startedPlaybackId) {
              post({ type: "state", playbackId: startedPlaybackId, state: "failed" });
              post({ type: "error", playbackId: startedPlaybackId, mediaErrorCode: 4 });
            }
          });
          dashPlayer.initialize(video, command.streamUri, !preparing);
        } catch {
          post({ type: "state", playbackId: startedPlaybackId, state: "failed" });
          post({ type: "error", playbackId: startedPlaybackId, mediaErrorCode: 4 });
        }
      } else {
        if (!validId(activePlaybackId)) return;
        video.src = "https://launchless-media.local/media/" + encodeURIComponent(activePlaybackId);
        video.load();
        if (!preparing) play();
      }
      return;
    }
    if (command.type === "clear") {
      if (!validId(command.playbackId) || command.playbackId !== current()) return;
      const clearedId = current();
      resetDashPlayer();
      video.pause();
      video.removeAttribute("src");
      video.load();
      activePlaybackId = null;
      firstFrameSent = false;
      preparing = playWhenReady = false;
      post({ type: "cleared", playbackId: clearedId });
      return;
    }
    if (!validId(command.playbackId) || command.playbackId !== current()) return;
    switch (command.type) {
      case "play":
        if (preparing && video.readyState < HTMLMediaElement.HAVE_FUTURE_DATA) playWhenReady = true;
        else play();
        preparing = false;
        break;
      case "pause": playWhenReady = false; video.pause(); break;
      case "seek":
        if (seekable() && finite(command.positionSeconds)) {
          const start = video.seekable.start(0);
          const end = video.seekable.end(video.seekable.length - 1);
          video.currentTime = Math.min(end, Math.max(start, command.positionSeconds));
        }
        break;
      case "volume": if (Number.isFinite(command.volume)) video.volume = Math.min(1, Math.max(0, command.volume)); break;
      case "mute": if (typeof command.muted === "boolean") video.muted = command.muted; break;
    }
  });

  const initialPlaybackId = new URLSearchParams(window.location.search).get("playbackId");
  if (validId(initialPlaybackId)) post({ type: "ready", playbackId: initialPlaybackId });
})();
