// SoundPair Video Sync - Popup Script

let isUpdating = false;

function renderDisconnected() {
  const appStatus = document.getElementById("appStatus");
  const streamState = document.getElementById("streamState");
  const offsetVal = document.getElementById("offsetVal");
  if (appStatus) {
    appStatus.textContent = "Disconnected";
    appStatus.className = "badge badge-offline";
  }
  if (streamState) {
    streamState.textContent = "Idle";
    streamState.style.color = "#E0E0E0";
  }
  if (offsetVal) {
    offsetVal.textContent = "0 ms";
  }
}

function updatePopupUI() {
  if (isUpdating) return;
  isUpdating = true;

  chrome.runtime.sendMessage({ type: "GET_SOUNDPAIR_STATE" }, (state) => {
    isUpdating = false;
    if (chrome.runtime.lastError || !state) {
      renderDisconnected();
      return;
    }

    const appStatus = document.getElementById("appStatus");
    const streamState = document.getElementById("streamState");
    const offsetVal = document.getElementById("offsetVal");
    if (!appStatus || !streamState || !offsetVal) return;

    if (state.connected) {
      appStatus.textContent = `Connected (${state.port})`;
      appStatus.className = "badge badge-online";
    } else {
      appStatus.textContent = "Disconnected";
      appStatus.className = "badge badge-offline";
    }

    if (state.connected && state.isStreaming) {
      streamState.textContent = "Streaming 🟢";
      streamState.style.color = "#2ECC71";
    } else {
      streamState.textContent = "Idle";
      streamState.style.color = "#E0E0E0";
    }

    const offsetMs = Number(state.offsetMs) || 0;
    offsetVal.textContent = (state.connected && state.isStreaming && offsetMs > 0)
      ? `+${offsetMs} ms (Delays Video)`
      : "0 ms";
  });
}

document.addEventListener("DOMContentLoaded", () => {
  updatePopupUI();
  setInterval(updatePopupUI, 1000);
});
