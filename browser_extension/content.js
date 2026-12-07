// SoundPair Video Sync - Content Script

(function () {
  let currentState = {
    connected: false,
    isStreaming: false,
    offsetMs: 0
  };

  const activeSyncWrappers = new Map();

  // Listen for updates from background service worker
  chrome.runtime.onMessage.addListener((message) => {
    if (message.type === "SOUNDPAIR_STATE_UPDATE") {
      currentState = message.state;
      applySyncToAllVideos();
    }
  });

  // Request initial state on load
  chrome.runtime.sendMessage({ type: "GET_SOUNDPAIR_STATE" }, (state) => {
    if (chrome.runtime.lastError) return;
    if (state) {
      currentState = state;
      applySyncToAllVideos();
    }
  });

  function applySyncToAllVideos() {
    for (const [video, wrapper] of activeSyncWrappers.entries()) {
      if (!video.isConnected) {
        wrapper.destroy();
        activeSyncWrappers.delete(video);
      }
    }

    const videos = document.querySelectorAll("video");
    videos.forEach((video) => {
      let wrapper = activeSyncWrappers.get(video);
      if (!wrapper) {
        wrapper = setupVideoSync(video);
        activeSyncWrappers.set(video, wrapper);
      }
      wrapper.updateState(currentState);
    });
  }

  function setupVideoSync(video) {
    let canvas = null;
    let ctx = null;
    let animFrameId = null;
    const frameBuffer = [];
    let isDelayActive = false;
    let bufferGeneration = 0;
    let captureInFlight = false;
    const originalOpacity = video.style.opacity || "";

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
      if (canvas && canvas.parentElement === video.parentElement && document.contains(canvas)) return;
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
          video.parentElement.style.position = "relative";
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

      if (canvas.width !== video.videoWidth && video.videoWidth > 0) {
        canvas.width = video.videoWidth;
        canvas.height = video.videoHeight;
      }
    }

    function renderLoop() {
      if (!isDelayActive || !video || !video.isConnected || video.paused || video.ended) {
        animFrameId = null;
        return;
      }

      syncCanvasBounds();

      const captureTime = performance.now();
      const targetDelay = currentState.offsetMs;

      // Capture current video frame into buffer if canvas dimensions are valid
      if (!captureInFlight && video.videoWidth > 0 && video.videoHeight > 0) {
        captureInFlight = true;
        const captureGen = bufferGeneration;
        createImageBitmap(video).then((bitmap) => {
          captureInFlight = false;
          if (captureGen !== bufferGeneration || !isDelayActive || !video.isConnected || video.paused || video.ended) {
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
            if (canvas.style.display !== "block") {
              canvas.style.display = "block";
              video.style.opacity = "0.001";
            }
            ctx.drawImage(frameToRender.bitmap, 0, 0, canvas.width, canvas.height);
            frameToRender.bitmap.close();
          }

          // Keep buffer bounded (max 2 seconds)
          const maxAge = renderNow - 2000;
          while (frameBuffer.length > 0 && frameBuffer[0].time < maxAge) {
            const old = frameBuffer.shift();
            if (old && old.bitmap) old.bitmap.close();
          }
        }).catch(() => {
          captureInFlight = false;
          // Cross-origin or DRM frame capture restriction
        });
      }

      animFrameId = requestAnimationFrame(renderLoop);
    }

    function onPlay() {
      if (isDelayActive && !animFrameId && !video.paused && !video.ended) {
        animFrameId = requestAnimationFrame(renderLoop);
      }
    }

    function onPauseOrEndOrSeek() {
      if (animFrameId) {
        cancelAnimationFrame(animFrameId);
        animFrameId = null;
      }
      clearBuffer();
      if (canvas) {
        canvas.style.display = "none";
      }
      if (video) {
        video.style.opacity = originalOpacity;
      }
    }

    function onSeeked() {
      clearBuffer();
      if (isDelayActive && !video.paused && !video.ended && !animFrameId) {
        animFrameId = requestAnimationFrame(renderLoop);
      }
    }

    video.addEventListener("play", onPlay);
    video.addEventListener("pause", onPauseOrEndOrSeek);
    video.addEventListener("ended", onPauseOrEndOrSeek);
    video.addEventListener("seeking", onPauseOrEndOrSeek);
    video.addEventListener("seeked", onSeeked);

    function startDelay() {
      if (isDelayActive) return;
      ensureCanvas();
      if (!canvas) return;

      isDelayActive = true;

      if (!video.paused && !video.ended && !animFrameId) {
        animFrameId = requestAnimationFrame(renderLoop);
      }
    }

    function stopDelay() {
      if (!isDelayActive) return;
      isDelayActive = false;

      if (animFrameId) {
        cancelAnimationFrame(animFrameId);
        animFrameId = null;
      }

      if (canvas) {
        canvas.style.display = "none";
      }
      if (video) {
        video.style.opacity = originalOpacity;
      }

      clearBuffer();
    }

    function destroy() {
      stopDelay();
      video.removeEventListener("play", onPlay);
      video.removeEventListener("pause", onPauseOrEndOrSeek);
      video.removeEventListener("ended", onPauseOrEndOrSeek);
      video.removeEventListener("seeking", onPauseOrEndOrSeek);
      video.removeEventListener("seeked", onSeeked);
      if (canvas && canvas.parentElement) {
        canvas.parentElement.removeChild(canvas);
      }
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

  // Observe dynamically added/removed videos
  let mutationTimer = null;
  const observer = new MutationObserver(() => {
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
