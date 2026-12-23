// SoundPair Video Sync - Content Script

(function () {
  let currentState = {
    connected: false,
    isStreaming: false,
    offsetMs: 0
  };
  let hasReceivedPushUpdate = false;

  const activeSyncWrappers = new Map();

  // Listen for updates from background service worker
  chrome.runtime.onMessage.addListener((message) => {
    if (message?.type === "SOUNDPAIR_STATE_UPDATE" && message.state) {
      hasReceivedPushUpdate = true;
      currentState = message.state;
      applySyncToAllVideos();
    }
  });

  // Request initial state on load
  chrome.runtime.sendMessage({ type: "GET_SOUNDPAIR_STATE" }, (state) => {
    if (chrome.runtime.lastError) return;
    if (state && !hasReceivedPushUpdate) {
      currentState = state;
      applySyncToAllVideos();
    }
  });

  function collectVideos(root, result) {
    if (!root) return;
    const videos = root.querySelectorAll ? root.querySelectorAll("video") : [];
    for (const v of videos) {
      result.push(v);
    }
    const all = root.querySelectorAll ? root.querySelectorAll("*") : [];
    for (const el of all) {
      if (el.shadowRoot) {
        collectVideos(el.shadowRoot, result);
      }
    }
  }

  function applySyncToAllVideos() {
    for (const [video, wrapper] of activeSyncWrappers.entries()) {
      if (!video.isConnected) {
        wrapper.destroy();
        activeSyncWrappers.delete(video);
      }
    }

    const videos = [];
    collectVideos(document, videos);
    for (const video of videos) {
      let wrapper = activeSyncWrappers.get(video);
      if (!wrapper) {
        wrapper = setupVideoSync(video);
        activeSyncWrappers.set(video, wrapper);
      }
      wrapper.updateState(currentState);
    }
  }

  function setupVideoSync(video) {
    let canvas = null;
    let ctx = null;
    let animFrameId = null;
    const frameBuffer = [];
    let isDelayActive = false;
    let bufferGeneration = 0;
    let captureInFlight = false;
    let savedInlineOpacity = null;
    let modifiedParent = null;
    let previousParentInlinePosition = "";
    let consecutiveCaptureErrors = 0;
    let drmBlocked = false;

    function hideOverlayCanvas() {
      if (canvas && canvas.style.display !== "none") {
        canvas.style.display = "none";
      }
      if (savedInlineOpacity !== null && video) {
        video.style.opacity = savedInlineOpacity;
        savedInlineOpacity = null;
      }
    }

    function showOverlayCanvas() {
      if (!canvas) return;
      if (canvas.style.display !== "block") {
        if (savedInlineOpacity === null) {
          savedInlineOpacity = video.style.opacity || "";
        }
        canvas.style.display = "block";
        video.style.opacity = "0.001";
      }
    }

    function clearBuffer() {
      bufferGeneration++;
      while (frameBuffer.length > 0) {
        const item = frameBuffer.shift();
        if (item && item.bitmap) {
          try { item.bitmap.close(); } catch {}
        }
      }
    }

    function ensureCanvas() {
      if (canvas && canvas.parentElement === video.parentElement && canvas.isConnected) return;
      if (canvas && canvas.parentElement) {
        canvas.parentElement.removeChild(canvas);
      }

      canvas = document.createElement("canvas");
      canvas.className = "soundpair-sync-canvas";
      canvas.style.position = "absolute";
      canvas.style.pointerEvents = "none";
      canvas.style.zIndex = "10";
      canvas.style.display = "none";

      if (video.parentElement) {
        const parentPos = window.getComputedStyle(video.parentElement).position;
        if (parentPos === "static") {
          modifiedParent = video.parentElement;
          previousParentInlinePosition = modifiedParent.style.position || "";
          modifiedParent.style.position = "relative";
        }
        video.parentElement.appendChild(canvas);
      }
      ctx = canvas.getContext("2d", { alpha: false });
    }

    function syncCanvasBounds() {
      if (!canvas || !video) return;
      canvas.style.left = video.offsetLeft + "px";
      canvas.style.top = video.offsetTop + "px";
      canvas.style.width = video.clientWidth + "px";
      canvas.style.height = video.clientHeight + "px";

      if ((canvas.width !== video.videoWidth || canvas.height !== video.videoHeight) &&
          video.videoWidth > 0 && video.videoHeight > 0) {
        canvas.width = video.videoWidth;
        canvas.height = video.videoHeight;
      }
    }

    function renderLoop() {
      if (!isDelayActive || !video || !video.isConnected || video.paused || video.ended || document.hidden || document.fullscreenElement === video) {
        if (!video || !video.isConnected || document.hidden || document.fullscreenElement === video) {
          hideOverlayCanvas();
          clearBuffer();
        }
        animFrameId = null;
        return;
      }

      syncCanvasBounds();

      const captureTime = performance.now();
      const targetDelay = currentState.offsetMs;

      // Capture current video frame into buffer if canvas dimensions are valid
      if (!drmBlocked && !captureInFlight && video.videoWidth > 0 && video.videoHeight > 0) {
        captureInFlight = true;
        const captureGen = bufferGeneration;
        createImageBitmap(video).then((bitmap) => {
          captureInFlight = false;
          consecutiveCaptureErrors = 0;
          if (captureGen !== bufferGeneration || !isDelayActive || !video.isConnected || video.paused || video.ended || document.hidden || document.fullscreenElement === video) {
            bitmap.close();
            return;
          }

          frameBuffer.push({ bitmap, time: captureTime });

          // Find the delayed frame relative to current render time
          const renderNow = performance.now();
          const renderTime = renderNow - targetDelay;
          let frameToRender = null;

          while (frameBuffer.length > 0 && frameBuffer[0].time <= renderTime) {
            if (frameToRender && frameToRender.bitmap) {
              frameToRender.bitmap.close();
            }
            frameToRender = frameBuffer.shift();
          }

          if (frameToRender && ctx && canvas) {
            showOverlayCanvas();
            ctx.drawImage(frameToRender.bitmap, 0, 0, canvas.width, canvas.height);
            frameToRender.bitmap.close();
          }

          // Keep buffer bounded dynamically above targetDelay (supporting up to 3000ms+)
          const maxAge = renderNow - Math.max(2000, targetDelay + 500);
          while (frameBuffer.length > 0 && frameBuffer[0].time < maxAge) {
            const old = frameBuffer.shift();
            if (old && old.bitmap) old.bitmap.close();
          }
        }).catch(() => {
          captureInFlight = false;
          consecutiveCaptureErrors++;
          if (consecutiveCaptureErrors >= 3) {
            // DRM or cross-origin video: stop spinning frame captures for this source
            drmBlocked = true;
            hideOverlayCanvas();
            clearBuffer();
          }
        });
      }

      if (!drmBlocked) {
        animFrameId = requestAnimationFrame(renderLoop);
      } else {
        animFrameId = null;
      }
    }

    function scheduleLoopIfReady() {
      if (isDelayActive && !drmBlocked && !animFrameId && !video.paused && !video.ended && !document.hidden && document.fullscreenElement !== video) {
        animFrameId = requestAnimationFrame(renderLoop);
      }
    }

    function onPlay() {
      scheduleLoopIfReady();
    }

    function onPauseOrEndOrSeek() {
      if (animFrameId) {
        cancelAnimationFrame(animFrameId);
        animFrameId = null;
      }
      clearBuffer();
      hideOverlayCanvas();
    }

    function onSourceReset() {
      drmBlocked = false;
      consecutiveCaptureErrors = 0;
      onPauseOrEndOrSeek();
    }

    function onSeeked() {
      clearBuffer();
      scheduleLoopIfReady();
    }

    function onVisibilityOrFullscreenChange() {
      if (document.hidden || document.fullscreenElement === video) {
        onPauseOrEndOrSeek();
      } else {
        scheduleLoopIfReady();
      }
    }

    video.addEventListener("play", onPlay);
    video.addEventListener("pause", onPauseOrEndOrSeek);
    video.addEventListener("ended", onPauseOrEndOrSeek);
    video.addEventListener("seeking", onPauseOrEndOrSeek);
    video.addEventListener("seeked", onSeeked);
    video.addEventListener("emptied", onSourceReset);
    video.addEventListener("loadstart", onSourceReset);
    video.addEventListener("loadedmetadata", onSourceReset);
    document.addEventListener("visibilitychange", onVisibilityOrFullscreenChange);
    document.addEventListener("fullscreenchange", onVisibilityOrFullscreenChange);

    function startDelay() {
      if (isDelayActive) return;
      ensureCanvas();
      if (!canvas) return;

      isDelayActive = true;
      scheduleLoopIfReady();
    }

    function stopDelay() {
      if (!isDelayActive) return;
      isDelayActive = false;

      if (animFrameId) {
        cancelAnimationFrame(animFrameId);
        animFrameId = null;
      }

      hideOverlayCanvas();
      clearBuffer();
    }

    function destroy() {
      stopDelay();
      video.removeEventListener("play", onPlay);
      video.removeEventListener("pause", onPauseOrEndOrSeek);
      video.removeEventListener("ended", onPauseOrEndOrSeek);
      video.removeEventListener("seeking", onPauseOrEndOrSeek);
      video.removeEventListener("seeked", onSeeked);
      video.removeEventListener("emptied", onSourceReset);
      video.removeEventListener("loadstart", onSourceReset);
      video.removeEventListener("loadedmetadata", onSourceReset);
      document.removeEventListener("visibilitychange", onVisibilityOrFullscreenChange);
      document.removeEventListener("fullscreenchange", onVisibilityOrFullscreenChange);
      if (canvas && canvas.parentElement) {
        canvas.parentElement.removeChild(canvas);
      }
      if (modifiedParent && modifiedParent.isConnected && !modifiedParent.querySelector(".soundpair-sync-canvas")) {
        modifiedParent.style.position = previousParentInlinePosition;
      }
      modifiedParent = null;
      canvas = null;
      ctx = null;
    }

    return {
      updateState(state) {
        if (state.connected && state.isStreaming && state.offsetMs > 20) {
          startDelay();
        } else {
          stopDelay();
        }
      },
      destroy
    };
  }

  function mutationMayAffectVideo(mutations) {
    for (const m of mutations) {
      for (const n of m.addedNodes) {
        if (n.nodeType === 1 && (n.nodeName === "VIDEO" || (n.querySelector && n.querySelector("video")))) {
          return true;
        }
      }
      for (const n of m.removedNodes) {
        if (n.nodeType === 1 && (n.nodeName === "VIDEO" || activeSyncWrappers.size > 0)) {
          return true;
        }
      }
    }
    return false;
  }

  // Observe dynamically added/removed videos
  let mutationTimer = null;
  const observer = new MutationObserver((mutations) => {
    if (!mutationMayAffectVideo(mutations)) return;
    if (mutationTimer) return;
    mutationTimer = setTimeout(() => {
      mutationTimer = null;
      applySyncToAllVideos();
    }, 250);
  });
  observer.observe(document.body || document.documentElement, {
    childList: true,
    subtree: true
  });
})();
