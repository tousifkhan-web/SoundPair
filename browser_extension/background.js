// SoundPair Video Sync - Background Service Worker

const DEFAULT_STATE = {
  connected: false,
  isStreaming: false,
  offsetMs: 0,
  activePlayer: "None",
  port: 48888,
  lastCheck: 0
};

let soundPairState = { ...DEFAULT_STATE };
let lastBroadcastState = "";
const PORTS_TO_CHECK = [48888, 48889, 48890];
let pollTimerId = null;
let pollInFlight = null;

async function loadPersistedState() {
  try {
    const stored = await chrome.storage.local.get(["soundPairState", "lastBroadcastState"]);
    if (stored && stored.soundPairState) {
      soundPairState = { ...DEFAULT_STATE, ...stored.soundPairState };
    }
    if (typeof stored?.lastBroadcastState === "string") {
      lastBroadcastState = stored.lastBroadcastState;
    }
  } catch {
    // Ignore storage read errors
  }
}

async function persistState() {
  try {
    await chrome.storage.local.set({ soundPairState, lastBroadcastState });
  } catch {
    // Ignore storage write errors
  }
}

async function pollSoundPair() {
  if (pollInFlight) return pollInFlight;

  pollInFlight = (async () => {
    let found = false;

    for (const port of PORTS_TO_CHECK) {
      let timeoutId = null;
      try {
        const controller = new AbortController();
        timeoutId = setTimeout(() => controller.abort(), 800);

        const res = await fetch(`http://127.0.0.1:${port}/offset`, {
          signal: controller.signal,
          cache: "no-store"
        });

        if (res.ok) {
          const data = await res.json();
          soundPairState = {
            connected: true,
            isStreaming: !!data.isStreaming,
            offsetMs: Number(data.offsetMs) || 0,
            activePlayer: data.activePlayer || "None",
            port: port,
            lastCheck: Date.now()
          };
          found = true;
          break;
        }
      } catch (e) {
        // Port unreachable, check next
      } finally {
        if (timeoutId !== null) clearTimeout(timeoutId);
      }
    }

    if (!found) {
      soundPairState = {
        ...DEFAULT_STATE,
        port: soundPairState.port,
        lastCheck: Date.now()
      };
    }

    // Only broadcast to open tabs if state actually changed to save IPC overhead
    const stateSignature = `${soundPairState.connected}_${soundPairState.isStreaming}_${soundPairState.offsetMs}`;
    if (stateSignature !== lastBroadcastState) {
      lastBroadcastState = stateSignature;
      try {
        const tabs = await chrome.tabs.query({});
        for (const tab of tabs) {
          if (tab.id) {
            chrome.tabs.sendMessage(tab.id, {
              type: "SOUNDPAIR_STATE_UPDATE",
              state: soundPairState
            }).catch(() => {
              // Tab may not have content script loaded yet
            });
          }
        }
      } catch (err) {
        // Ignore tab query errors
      }
    }

    await persistState();

    // Adaptive scheduling: poll faster (2s) when actively streaming, back off (5s) when disconnected/idle
    const nextDelay = (soundPairState.connected && soundPairState.isStreaming) ? 2000 : 5000;
    clearTimeout(pollTimerId);
    pollTimerId = setTimeout(() => { pollSoundPair(); }, nextDelay);
  })().finally(() => {
    pollInFlight = null;
  });

  return pollInFlight;
}

function ensureAlarm() {
  try {
    chrome.alarms?.create("soundpair_poll", { periodInMinutes: 0.5 });
  } catch {
    // Ignore if alarms API is unavailable
  }
}

if (chrome.alarms?.onAlarm) {
  chrome.alarms.onAlarm.addListener((alarm) => {
    if (alarm.name === "soundpair_poll") {
      pollSoundPair();
    }
  });
}

if (chrome.runtime?.onStartup) {
  chrome.runtime.onStartup.addListener(() => {
    ensureAlarm();
    pollSoundPair();
  });
}

if (chrome.runtime?.onInstalled) {
  chrome.runtime.onInstalled.addListener(() => {
    ensureAlarm();
    pollSoundPair();
  });
}

// Initial hydration & poll
ensureAlarm();
loadPersistedState().then(() => pollSoundPair());

// Listen for messages from popup or content scripts
chrome.runtime.onMessage.addListener((message, sender, sendResponse) => {
  if (message?.type === "GET_SOUNDPAIR_STATE") {
    (async () => {
      if (soundPairState.lastCheck === 0) {
        await loadPersistedState();
      }
      if (Date.now() - soundPairState.lastCheck > 1500) {
        await pollSoundPair();
      }
      sendResponse(soundPairState);
    })();
    return true;
  }
});
