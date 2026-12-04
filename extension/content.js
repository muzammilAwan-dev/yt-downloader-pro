/**
 * @fileoverview DOM Injection Controller
 * Site-agnostic: reads everything about "where am I / what can I do here"
 * from sites.js's SITE config, so adding a new site never touches this file.
 * @version 6.3.2
 */

(function() {
  'use strict';

  const CONFIG = {
    CONTAINER_ID: 'yt-dlp-container',
    CHANNEL_CONTAINER_ID: 'yt-dlp-channel-container',
  };

  // Bail out entirely if this page isn't one of our configured sites.
  // Every site here is declared statically in the manifest (like YouTube
  // always was) so this always has a match on a supported site's pages.
  const SITE = (typeof getSiteForUrl === 'function') ? getSiteForUrl(window.location.href) : null;
  if (!SITE) {
    if (typeof ytdlpLog === 'function') ytdlpLog('warn', 'content', 'No site matched this URL - content script loaded but is doing nothing here');
    return;
  }
  if (typeof ytdlpLog === 'function') ytdlpLog('info', 'content', 'Site matched, content script active', { site: SITE.id, feedStyle: !!SITE.feedStyle });

  // 'always' | 'fade' | 'hidden' - how the on-page button/widget behaves.
  // 'fade' (the default) dims it after a couple seconds of inactivity and
  // brings it back to full opacity on hover/scroll/click, the same pattern
  // YouTube's own player controls use - so watching a reel or a video
  // doesn't mean staring at a button the whole time. 'hidden' skips on-page
  // UI entirely; the toolbar badge (set from background.js) still reports
  // how many videos were found either way.
  let VISIBILITY_MODE = 'fade';

  // Every configured site is active automatically, same as YouTube always
  // was - this only stops it if the user explicitly turned this one site
  // off in the popup's Settings panel.
  chrome.storage.sync.get(['disabledSites', 'buttonVisibility'], (res) => {
    if ((res.disabledSites || []).includes(SITE.id)) {
      ytdlpLog('info', 'content', 'Site is disabled in Settings, not initializing', { site: SITE.id });
      return;
    }
    if (res.buttonVisibility) VISIBILITY_MODE = res.buttonVisibility;
    ytdlpLog('info', 'content', 'Initializing', { site: SITE.id, visibilityMode: VISIBILITY_MODE });
    initialize();
  });

  function initialize() {
    if (VISIBILITY_MODE === 'fade') setupIdleFade();
    enforceButtonPresence();

    // FIX: replaced a setInterval(..., 1000) poll with a MutationObserver.
    // Polling every second made sense for one SPA; doing that on every one
    // of several more SPA sites at once is wasteful and visibly laggy.
    // Debounced so a burst of DOM mutations (typical on React/SPA sites)
    // only triggers one recheck, not dozens.
    let debounceHandle = null;
    const observer = new MutationObserver(() => {
      clearTimeout(debounceHandle);
      debounceHandle = setTimeout(enforceButtonPresence, 150);
    });
    observer.observe(document.body, { childList: true, subtree: true });

    // SPA route changes often don't fire any DOM mutation near the anchor
    // point (e.g. YouTube's own navigation events) - also recheck on those.
    window.addEventListener('yt-navigate-finish', enforceButtonPresence);
    window.addEventListener('popstate', enforceButtonPresence);

    // FIX: two real cases the MutationObserver above doesn't reliably catch:
    //  1. Opening a reel from a feed as a modal/lightbox (Instagram) - the
    //     video element can exist in the DOM before it's actually sized/
    //     ready, so the mutation-triggered check can run too early and see
    //     a 0-area video, then nothing re-checks once it's actually ready.
    //  2. Swiping to the next reel in an already-open reels view (Facebook,
    //     Instagram) - the NEXT video often just starts playing in place
    //     without any new DOM node being inserted at all, so there's no
    //     mutation to observe in the first place.
    // 'loadedmetadata'/'play' on a <video> don't bubble, but a capture-phase
    // listener on document still sees every one on its way down to the
    // target, regardless of bubbling - this catches both cases precisely,
    // without resorting to blind polling.
    let mediaEventHandle = null;
    const onMediaEvent = () => {
      clearTimeout(mediaEventHandle);
      mediaEventHandle = setTimeout(enforceButtonPresence, 120);
    };
    document.addEventListener('loadedmetadata', onMediaEvent, true);
    document.addEventListener('play', onMediaEvent, true);

    // FIX: scrolling a feed into view over an already-rendered video (no
    // DOM mutation, nothing loads) also needs a full recheck, not just a
    // reposition of whatever button already exists.
    let scrollHandle = null;
    window.addEventListener('scroll', () => {
      clearTimeout(scrollHandle);
      scrollHandle = setTimeout(enforceButtonPresence, 200);
    }, { passive: true, capture: true });
  }

  const FADE_TARGET_CLASS = 'yt-dlp-fade-target';
  const IDLE_DELAY_MS = 2500;
  let idleTimerHandle = null;

  function markFadeTargetsActive() {
    document.querySelectorAll(`.${FADE_TARGET_CLASS}`).forEach(el => el.classList.remove('yt-dlp-idle'));
    clearTimeout(idleTimerHandle);
    idleTimerHandle = setTimeout(() => {
      document.querySelectorAll(`.${FADE_TARGET_CLASS}`).forEach(el => el.classList.add('yt-dlp-idle'));
    }, IDLE_DELAY_MS);
  }

  function setupIdleFade() {
    ['mousemove', 'scroll', 'keydown', 'click', 'touchstart'].forEach(evt =>
      window.addEventListener(evt, markFadeTargetsActive, { passive: true })
    );
    markFadeTargetsActive(); // start the first idle timer
  }

  /** Reports how many videos are on this tab right now, for the toolbar badge (background.js). Works regardless of VISIBILITY_MODE - the badge is the always-available fallback. */
  function reportVideoCount(count) {
    try { chrome.runtime.sendMessage({ action: 'report_video_count', count }); } catch { /* service worker asleep/unreachable, non-fatal */ }
  }

  function findFirstMatch(selectors) {
    for (const sel of selectors) {
      try {
        const el = document.querySelector(sel);
        if (el) return el;
      } catch { /* invalid selector for this DOM, skip */ }
    }
    return null;
  }

  /**
   * How much of `rect` actually overlaps the current viewport, as a 0-1
   * fraction of the element's own area. Used to pick the video that's
   * actually on screen out of several loaded at once (feed-style sites).
   */
  function visibleAreaRatio(rect) {
    const vw = window.innerWidth, vh = window.innerHeight;
    const visibleW = Math.max(0, Math.min(rect.right, vw) - Math.max(rect.left, 0));
    const visibleH = Math.max(0, Math.min(rect.bottom, vh) - Math.max(rect.top, 0));
    const ownArea = rect.width * rect.height;
    if (ownArea <= 0) return 0;
    return (visibleW * visibleH) / ownArea;
  }

  /**
   * Structural fallback for when no curated selector matches (a layout
   * change, or a site with no stable selectors at all - see sites.js notes
   * for Instagram/Facebook). Every video-hosting site must emit a real
   * <video> element to play anything, so find the one most visible right
   * now (not just the first in DOM order - feed-style sites like Instagram
   * Reels/TikTok keep several loaded simultaneously) and walk up a few
   * ancestors to something roomier than the bare tag.
   */
  function findBestVisibleVideo() {
    const videos = Array.from(document.querySelectorAll('video'));
    let best = null, bestRatio = 0;
    for (const v of videos) {
      const ratio = visibleAreaRatio(v.getBoundingClientRect());
      if (ratio > bestRatio) { bestRatio = ratio; best = v; }
    }
    return bestRatio > 0.4 ? best : null; // require it to be substantially on-screen
  }

  /**
   * FIX: several sites (Instagram home feed, Facebook home feed, Reddit
   * home feed) embed a fully playable video directly in the feed with the
   * URL never changing - SITE.isVideoPage(url) alone can never catch that,
   * since there's no dedicated "video page" URL to match. This checks
   * "is there actually a substantially-visible video right now" instead,
   * as a second, URL-independent signal.
   *
   * findBestVisibleVideo() only sees real <video> tags. Some sites (Reddit's
   * shreddit-player) wrap the real <video> in a custom element, likely
   * behind shadow DOM, invisible to a plain 'video' query - so this also
   * checks the site's own curated selectors directly and accepts a match
   * if THAT element is substantially on screen, even with no <video> tag
   * visible to us at all.
   */
  // ===========================================================================
  // FEED-STYLE SITES (instagram / facebook / tiktok)
  //
  // These sites keep several <video> elements alive at once (prefetch) and
  // swap content in place, so a button baked into each post's DOM doesn't
  // survive. Instead ONE normal download button (same dropdown as every other
  // site) floats over whichever video is actually in view and follows it as
  // you scroll/swipe. Its target URL is resolved from that exact video at the
  // moment you click - so "which one is it" is never a question: it's the one
  // the button is sitting on.
  // ===========================================================================

  /** 0 when the rect isn't substantially on screen, else a score favouring big, centred, (playing) media. */
  function visibleScore(r, playing) {
    const vw = window.innerWidth, vh = window.innerHeight;
    const visW = Math.max(0, Math.min(r.right, vw) - Math.max(r.left, 0));
    const visH = Math.max(0, Math.min(r.bottom, vh) - Math.max(r.top, 0));
    const visArea = visW * visH;
    if (visArea < Math.min(r.width * r.height, vw * vh) * 0.4) return 0;
    const dist = Math.hypot((r.left + r.right) / 2 - vw / 2, (r.top + r.bottom) / 2 - vh / 2) / Math.hypot(vw / 2, vh / 2);
    const score = visArea * (1 - 0.5 * Math.min(dist, 1));
    return playing ? score * 2 : score;
  }

  /** Every <img> on the page, plus those a site keeps inside an open shadow root (SITE.imageShadowHosts lists the hosts to look in). */
  function allImages() {
    const imgs = Array.from(document.querySelectorAll('img'));
    if (SITE.imageShadowHosts) {
      document.querySelectorAll(SITE.imageShadowHosts).forEach((h) => { if (h.shadowRoot) imgs.push(...h.shadowRoot.querySelectorAll('img')); });
    }
    return imgs;
  }

  /** What the user is looking at right now: { el, kind: 'video' | 'image' } or null. */
  function findActiveMedia() {
    let best = null, bestScore = 0;
    const videoRects = [];
    document.querySelectorAll('video').forEach((v) => {
      const r = v.getBoundingClientRect();
      if (r.width < 120 || r.height < 120) return;
      videoRects.push(r);
      const sc = visibleScore(r, !v.paused && !v.ended);
      if (sc > bestScore) { bestScore = sc; best = { el: v, kind: 'video' }; }
    });
    if (SITE.hostVideoSelector) {
      document.querySelectorAll(SITE.hostVideoSelector).forEach((h) => {
        const r = h.getBoundingClientRect();
        if (r.width < 120 || r.height < 120) return;
        videoRects.push(r);
        const sc = visibleScore(r, false);
        if (sc > bestScore) { bestScore = sc; best = { el: h, kind: 'video' }; }
      });
    }
    if (SITE.imagePosts) {
      allImages().forEach((img) => {
        if (SITE.imageReject && SITE.imageReject(img)) return;
        const r = img.getBoundingClientRect();
        if (r.width < 240 || r.height < 240) return; // avatars, icons, emoji, story-tray thumbs
        const src = img.currentSrc || img.src;
        if (!src || src.startsWith('blob:')) return;
        if (SITE.imageSrcRegex && !SITE.imageSrcRegex.test(src)) return;
        const cx = (r.left + r.right) / 2, cy = (r.top + r.bottom) / 2;
        if (videoRects.some(vr => cx > vr.left && cx < vr.right && cy > vr.top && cy < vr.bottom)) return; // a video's poster frame, not a photo post
        const sc = visibleScore(r, false);
        if (sc > bestScore) { bestScore = sc; best = { el: img, kind: 'image' }; }
      });
    }
    return best;
  }

  /** Strip tracking junk (?__cft__=..., ?igsh=..., ?img_index=...) down to the canonical post URL. */
  function normalizePostUrl(href) {
    try {
      const u = new URL(href, window.location.href);
      if (SITE.id === 'facebook') {
        const v = u.searchParams.get('v');
        if (/^\/watch\/?$/.test(u.pathname) && v) return `${u.origin}/watch/?v=${v}`;
        const sid = u.searchParams.get('story_fbid');
        if (/story\.php$/.test(u.pathname) && sid) return `${u.origin}${u.pathname}?story_fbid=${sid}&id=${u.searchParams.get('id') || ''}`;
      }
      return u.origin + u.pathname;
    } catch { return null; }
  }

  /** The post/article wrapping this video, so we only look at THIS post's links. */
  function containerFor(videoEl) {
    const post = videoEl.closest('article, [role="article"]');
    if (post) return post;
    // No semantic wrapper (reel viewers): climb until a second video shows up, i.e. we've left this video's own subtree.
    let node = videoEl, best = videoEl.parentElement || videoEl;
    for (let i = 0; i < 30 && node.parentElement; i++) {
      node = node.parentElement;
      if (node.querySelectorAll('video').length > 1) break;
      best = node;
    }
    return best;
  }

  /** { url, via } for a given video. url is null when no trustworthy link can be found. */
  function resolveVideoUrl(videoEl) {
    if (SITE.resolvePostUrl) {
      try {
        const hooked = SITE.resolvePostUrl(videoEl);
        if (hooked) { const url = normalizePostUrl(hooked); if (url) return { url, via: 'site-hook', diag: hookDiagFor() }; }
      } catch { /* fall through to the generic strategies */ }
    }
    if (SITE.isVideoPage(window.location.href)) {
      return { url: normalizePostUrl(window.location.href), via: 'page-url' }; // reel/video opened full-page or as a modal: URL tracks the current item
    }
    const re = SITE.postLinkRegex;
    const root = containerFor(videoEl);
    if (re && root) {
      for (const a of root.querySelectorAll('a[href]')) {
        if (re.test(a.href)) { const url = normalizePostUrl(a.href); if (url) return { url, via: 'permalink' }; }
      }
    }
    const all = root ? Array.from(root.querySelectorAll('a[href]')) : [];
    return { url: null, via: 'none', diag: { root: root && root.tagName, anchors: all.length, sample: all.slice(0, 12).map(a => (a.getAttribute('href') || '').slice(0, 70)), hook: hookDiagFor() } };
  }

  /** What the site's resolvePostUrl hook tried (if it keeps notes), so a failure in the log says WHY, not just "none". */
  function hookDiagFor() {
    try { return SITE.hookDiag ? SITE.hookDiag() : undefined; } catch { return undefined; }
  }

  /**
   * Facebook leaves a post's timestamp link as a placeholder ("#" or "?__cft__=...")
   * until the pointer hovers it, then swaps in the real permalink. Fire the same
   * hover/focus events on those placeholders so the real href gets filled in.
   */
  function primeLinks(root) {
    if (!root) return 0;
    let n = 0;
    root.querySelectorAll('a[href]').forEach((a) => {
      if (n >= 12) return;
      const h = a.getAttribute('href') || '';
      if (h === '#' || h === '' || h.startsWith('?')) {
        a.dispatchEvent(new MouseEvent('mouseover', { bubbles: true, cancelable: true, view: window }));
        a.dispatchEvent(new MouseEvent('mouseenter', { bubbles: false, view: window }));
        a.dispatchEvent(new FocusEvent('focusin', { bubbles: true }));
        n++;
      }
    });
    return n;
  }

  async function resolveVideoUrlWithPrime(videoEl) {
    let r = resolveVideoUrl(videoEl);
    if (!r.url && primeLinks(containerFor(videoEl)) > 0) {
      await new Promise(res => setTimeout(res, 200));
      r = resolveVideoUrl(videoEl);
      r.primed = true;
    }
    ytdlpLog(r.url ? 'info' : 'warn', 'content', 'Resolved on click', { site: SITE.id, via: r.via, url: r.url, primed: !!r.primed, diag: r.diag });
    return r;
  }

  function imageSrcFor(imgEl) {
    let direct = null;
    try { direct = imgEl && SITE.imageOriginalSrc ? SITE.imageOriginalSrc(imgEl) : null; } catch { /* fall back to the visible src */ }
    if (direct) return direct;
    const src = imgEl && (imgEl.currentSrc || imgEl.src);
    return src && SITE.imageUrlTransform ? SITE.imageUrlTransform(src) : src;
  }

  async function downloadImage(imgEl) {
    const src = imageSrcFor(imgEl);
    if (!src) { showToast("Couldn't read this image's address.", 'error'); return; }
    try {
      const res = await chrome.runtime.sendMessage({ action: 'download_image', url: src, site: SITE.id });
      if (!res || !res.ok) throw new Error((res && res.error) || 'Download failed');
      showToast('Image saved to Downloads/YT Downloader Pro');
    } catch (err) {
      showToast(`Error: ${err.message}`, 'error');
    }
  }

  // The toolbar popup asks "what would the floating button download right now?" so both entry points always agree.
  chrome.runtime.onMessage.addListener((req, _sender, sendResponse) => {
    if (req && req.action === 'native_event') { // how a download sent through Native Messaging ended (see native.js)
      if (req.event === 'error') showToast(`Download failed: ${req.reason || 'unknown error'}`, 'error');
      return;
    }
    if (!req || req.action !== 'get_active_target') return;
    (async () => {
      try {
        if (!SITE.feedStyle) {
          sendResponse(SITE.isVideoPage(window.location.href)
            ? { ok: true, kind: 'video', url: window.location.href }
            : { ok: false, error: 'Open a video page first.' });
          return;
        }
        const media = findActiveMedia();
        if (!media) { sendResponse({ ok: false, error: 'No video or image is in view on this page.' }); return; }
        if (media.kind === 'image') { sendResponse({ ok: true, kind: 'image', src: imageSrcFor(media.el) }); return; }
        const r = await resolveVideoUrlWithPrime(media.el);
        sendResponse(r.url ? { ok: true, kind: 'video', url: r.url }
                           : { ok: false, error: unresolvedMessage() });
      } catch (e) {
        sendResponse({ ok: false, error: String((e && e.message) || e) });
      }
    })();
    return true; // async response
  });

  let pendingFeedPromise = Promise.resolve(null); // URL being resolved for the click that opened the dropdown (scrolling afterwards can't change the target)
  let lastFeedKey = '';
  let lastResolvedEl = null, lastResolvedInfo = null, lastResolvedAt = 0;

  /** What to tell the user when a feed video's link can't be worked out. Sites can override it (clicking a TikTok video pauses it, it doesn't open it). */
  function unresolvedMessage() {
    return SITE.unresolvedHint || "Couldn't find this video's link. Click the video to open it on its own page, then try again.";
  }

  function syncFeedButton(hidden) {
    let existing = document.getElementById(CONFIG.CONTAINER_ID);
    const media = findActiveMedia();
    reportVideoCount(media ? 1 : 0);

    // The resolver (esp. TikTok's multi-source one) does real work, and this runs on every scroll/mutation tick. The URL here
    // is only used for the debug-log key; the click handler always re-resolves fresh. So re-resolve only when the video
    // element changes or every ~1.5s (feed sites recycle elements in place, so a short expiry still catches content swaps).
    let info = null;
    if (media && media.kind === 'video') {
      const now = Date.now();
      if (media.el !== lastResolvedEl || now - lastResolvedAt > 1500) { lastResolvedInfo = resolveVideoUrl(media.el); lastResolvedEl = media.el; lastResolvedAt = now; }
      info = lastResolvedInfo;
    }
    const key =media ? `${media.kind}|${info ? `${info.via}|${info.url}` : (media.el.currentSrc || media.el.src || '').slice(-40)}` : 'no-active-media';
    if (key !== lastFeedKey) {
      lastFeedKey = key;
      ytdlpLog(info && !info.url ? 'warn' : 'info', 'content', 'Active media', { site: SITE.id, kind: media && media.kind, via: info && info.via, url: info && info.url, diag: info && info.diag });
    }

    if (!media || hidden) {
      if (existing) { geometryTracked.delete(existing); existing.remove(); }
      return `feed:${media ? 'hidden' : 'none'}`;
    }
    // The button is shown for ANY video/image in view; the video's link is resolved when you click (see resolveVideoUrlWithPrime).
    if (existing && existing.dataset.mode !== media.kind) {
      geometryTracked.delete(existing); existing.remove(); existing = null;
    }
    if (!existing) {
      injectDownloadButton(media.el, 'geometry', media.kind);
    } else {
      existing._ytdlpAnchor = media.el;
      geometryTracked.set(existing, media.el);
      repositionGeometryTracked();
    }
    return `feed:${media.kind}${info ? ':' + info.via : ''}`;
  }

  function walkUpForContainer(el, preferAncestorTag) {
    if (preferAncestorTag) {
      const landmark = el.closest(preferAncestorTag);
      if (landmark) return landmark;
    }
    let node = el, depth = 0;
    while (node.parentElement && depth < 4) {
      const r = node.parentElement.getBoundingClientRect();
      if (r.width >= 200 && r.height >= 100) return node.parentElement;
      node = node.parentElement;
      depth++;
    }
    return node;
  }

  /**
   * Three-tier resolution: (1) a curated selector from sites.js - cheapest
   * and most precise when it holds up: (2) no selector matched, but a
   * visible <video> exists - fall back to structure/geometry instead of a
   * guess; (3) nothing at all - caller positions a fixed corner button.
   * Returns { anchor, tier } where tier is 'selector' | 'geometry' | 'body'.
   */
  function resolveAnchor(selectors, preferAncestorTag) {
    const bySelector = findFirstMatch(selectors);
    if (bySelector) {
      const el = preferAncestorTag ? (bySelector.closest(preferAncestorTag) || bySelector) : bySelector;
      return { anchor: el, tier: 'selector' };
    }
    const video = findBestVisibleVideo();
    if (video) {
      return { anchor: walkUpForContainer(video, preferAncestorTag), tier: 'geometry' };
    }
    return { anchor: document.body, tier: 'body' };
  }

  // Containers positioned via the geometry tier get repositioned here on
  // scroll/resize, reading each anchor's LIVE rect (not a frozen snapshot)
  // so they track reasonably well as the page scrolls.
  const geometryTracked = new Map(); // container -> anchorElement

  /**
   * Where a floating (position:fixed) overlay has to live to be visible. Normally <body>, but while an element is in browser
   * fullscreen ONLY that element's subtree is painted - a button on <body> silently disappears. Re-parent into the fullscreen
   * element then. (A <video>/<iframe> in fullscreen can't host children, so those fall back to body.)
   */
  function overlayHost() {
    const fs = document.fullscreenElement;
    return fs && !/^(VIDEO|IFRAME|CANVAS|IMG|OBJECT|EMBED)$/.test(fs.tagName) ? fs : document.body;
  }
  document.addEventListener('fullscreenchange', () => requestAnimationFrame(repositionGeometryTracked));

  function repositionGeometryTracked() {
    const host = overlayHost();
    geometryTracked.forEach((anchorEl, container) => {
      if (!anchorEl.isConnected || !document.body.contains(container)) { // isConnected, not body.contains: the anchor may live inside a shadow root (Reddit)
        geometryTracked.delete(container);
        return;
      }
      if (container.parentElement !== host) host.appendChild(container); // only geometry-tracked floating overlays are in this map; they always belong in the current host
      const r = anchorEl.getBoundingClientRect();
      container.style.position = 'fixed';
      if (container.classList.contains('yt-dlp-compact')) {
        // Small round button tucked into the media's top-right corner, 48px down so it clears the site's own top-row controls.
        const w = container.offsetWidth || 32;
        container.style.top = Math.min(Math.max(8, r.top + 48), window.innerHeight - 48) + 'px';
        container.style.left = Math.max(8, Math.min(window.innerWidth - w - 8, r.right - w - 10)) + 'px';
      } else {
        container.style.top = Math.max(8, r.top + 8) + 'px';
        container.style.left = Math.max(8, Math.min(window.innerWidth - 170, r.right - 150)) + 'px';
      }
      container.style.right = 'auto';
      container.style.bottom = 'auto';
    });
  }
  window.addEventListener('scroll', () => requestAnimationFrame(repositionGeometryTracked), { passive: true, capture: true });
  window.addEventListener('resize', () => requestAnimationFrame(repositionGeometryTracked), { passive: true });

  function placeContainer(container, anchor, tier, mode) {
    if (tier === 'body') {
      // No real anchor at all - blind fixed-corner placement (CSS classes
      // 'shorts-mode' / 'channel-fallback' handle this, applied by caller).
      document.body.appendChild(container);
      return;
    }
    if (tier === 'geometry') {
      overlayHost().appendChild(container);
      geometryTracked.set(container, anchor);
      repositionGeometryTracked();
      return;
    }
    // tier === 'selector'
    if (mode === 'append') {
      anchor.appendChild(container);
    } else {
      // Default for every non-YouTube site: insertAdjacentElement instead
      // of appendChild. Most of these sites are React-rendered: appending
      // a raw DOM node as a CHILD of a React-managed element risks React
      // wiping it out on the container's next re-render, since React has
      // no idea our node exists. Inserting as a SIBLING right after the
      // anchor avoids that entirely.
      anchor.insertAdjacentElement('afterend', container);
    }
  }

  function isStillCorrectlyPlaced(existingEl, anchor, tier) {
    if (!existingEl || !document.body.contains(existingEl)) return false;
    if (tier === 'body') return true; // blind corner fallback, no specific anchor to track
    if (tier === 'geometry') return existingEl._ytdlpAnchor === anchor;
    return existingEl.previousElementSibling === anchor || existingEl.parentElement === anchor;
  }

  let lastLoggedState = '';

  function enforceButtonPresence() {
    try {
      enforceButtonPresenceCore();
    } catch (err) {
      // FIX: previously an exception anywhere in here just silently aborted
      // the whole recheck with zero visible signal - the button would stop
      // updating and nothing would ever explain why. Now it's captured.
      ytdlpLog('error', 'content', 'enforceButtonPresence threw', { site: SITE.id, error: String(err && err.message || err), stack: err && err.stack });
    }
  }

  function enforceButtonPresenceCore() {
    const url = window.location.href;
    const hidden = VISIBILITY_MODE === 'hidden';
    let videoState = 'n/a';

    // feedStyle sites (Instagram, Facebook, TikTok): one floating button that follows the video in view.
    if (SITE.feedStyle) {
      videoState = syncFeedButton(hidden);
    } else {
      const existingButton = document.getElementById(CONFIG.CONTAINER_ID);
      const isVideo = SITE.isVideoPage(url); // never 'video visible somewhere': the command downloads window.location.href
      reportVideoCount(isVideo ? 1 : 0);
      videoState = `inline:${isVideo}`;

      if (!isVideo || hidden) {
        if (existingButton) { geometryTracked.delete(existingButton); existingButton.remove(); }
      } else {
        // Shorts keep several #movie_player nodes (prev/active/next) and re-render them as the video loads, so a button
        // appended inside one vanishes. Track the visible <video>'s geometry instead, like the feed sites do.
        const isShorts = SITE.id === 'youtube' && /\/shorts\//.test(url);
        const { anchor, tier } = resolveAnchor(isShorts ? [] : SITE.videoAnchorSelectors, SITE.preferAncestor);
        videoState += `:${tier}`;
        if (existingButton && !isStillCorrectlyPlaced(existingButton, anchor, tier)) {
          geometryTracked.delete(existingButton);
          existingButton.remove();
        }
        if (!document.getElementById(CONFIG.CONTAINER_ID)) injectDownloadButton(anchor, tier);
      }
    }

    // --- Channel/profile "download everything" button (unaffected by feedStyle - separate page/URL entirely) ---
    const existingChannelButton = document.getElementById(CONFIG.CHANNEL_CONTAINER_ID);
    const isChannel = SITE.features.channel && SITE.isChannelPage(url) && !SITE.isVideoPage(url);
    if (!isChannel || hidden) {
      if (existingChannelButton) { geometryTracked.delete(existingChannelButton); existingChannelButton.remove(); }
    } else {
      // channelFloating sites (TikTok) skip the page layout entirely: a fixed corner pill can't end up clipped, hidden or in the wrong place.
      const { anchor, tier } = SITE.channelFloating ? { anchor: document.body, tier: 'body' } : resolveAnchor(SITE.channelAnchorSelectors, SITE.preferAncestor);
      if (existingChannelButton && !isStillCorrectlyPlaced(existingChannelButton, anchor, tier)) {
        geometryTracked.delete(existingChannelButton);
        existingChannelButton.remove();
      }
      if (!document.getElementById(CONFIG.CHANNEL_CONTAINER_ID)) injectChannelButton(anchor, tier);
    }

    // Only log on an actual state change, not every debounced tick - keeps
    // the ring buffer meaningful instead of getting flooded during scrolling.
    const stateKey = `${videoState}|channel:${isChannel}`;
    if (stateKey !== lastLoggedState) {
      lastLoggedState = stateKey;
      ytdlpLog('info', 'content', 'State changed', { site: SITE.id, videoState, isChannel, url });
    }
  }

  function injectDownloadButton(anchor, tier, mode) {
    const imageMode = mode === 'image';
    const container = document.createElement('div');
    container.id = CONFIG.CONTAINER_ID;
    container.dataset.mode = imageMode ? 'image' : 'video';
    container.classList.add(FADE_TARGET_CLASS);
    container._ytdlpAnchor = anchor; // see isStillCorrectlyPlaced()

    // 'body' = no real anchor, blind fixed corner. 'geometry' = floating over a specific video/image: small round button.
    if (tier === 'body') container.classList.add('shorts-mode');
    if (tier === 'geometry') container.classList.add('yt-dlp-compact');

    const button = document.createElement('button');
    button.className = 'yt-dlp-btn';
    button.title = imageMode ? 'Download this image' : 'Download this video';
    button.setAttribute('aria-label', button.title);
    button.innerHTML = `<svg viewBox="0 0 24 24" aria-hidden="true" style="width:18px;height:18px;fill:currentColor;"><path d="M19 9h-4V3H9v6H5l7 7 7-7zM5 18v2h14v-2H5z"/></svg><span>${imageMode ? 'Image' : 'Download'}</span>`;
    container.appendChild(button);

    if (imageMode) {
      // Photos need no quality menu - one click saves the image currently in view.
      button.addEventListener('click', (e) => {
        e.stopPropagation();
        downloadImage(container._ytdlpAnchor);
      });
    } else {
      const dropdown = createDropdown();
      button.addEventListener('click', (e) => {
        e.stopPropagation();
        if (SITE.feedStyle) {
          const v = container._ytdlpAnchor;
          pendingFeedPromise = v ? resolveVideoUrlWithPrime(v).then(r => r.url) : Promise.resolve(null);
        }
        const isExpanded = dropdown.classList.contains('show');
        document.querySelectorAll('.yt-dlp-dropdown').forEach(d => d.classList.remove('show'));
        if (!isExpanded) dropdown.classList.add('show');
      });
      container.appendChild(dropdown);
    }

    placeContainer(container, anchor, tier, SITE.anchorMode || 'after');
  }

  function injectChannelButton(anchor, tier) {
    const container = document.createElement('div');
    ytdlpLog('info', 'content', 'Channel button injected', { site: SITE.id, tier, anchor: anchor && anchor.tagName });
    container.id = CONFIG.CHANNEL_CONTAINER_ID; // FIX: this id was accidentally dropped in an earlier edit, causing duplicate channel buttons on every recheck
    container.classList.add(FADE_TARGET_CLASS);
    container._ytdlpAnchor = anchor; // see isStillCorrectlyPlaced()
    if (tier === 'body') { container.classList.add('channel-fallback'); if (SITE.channelFloatCorner) container.dataset.corner = SITE.channelFloatCorner; } // corner: sites whose bottom-right is taken (Twitch chat box) float bottom-left

    const button = document.createElement('button');
    button.className = 'yt-dlp-btn yt-dlp-channel-btn';
    button.innerHTML = `<svg viewBox="0 0 24 24" aria-hidden="true" style="width:18px;height:18px;fill:currentColor;"><path d="M19 9h-4V3H9v6H5l7 7 7-7zM5 18v2h14v-2H5z"/></svg><span>Download all uploads</span>`;

    const dropdown = createChannelDropdown();

    button.addEventListener('click', (e) => {
      e.stopPropagation();
      const isExpanded = dropdown.classList.contains('show');
      document.querySelectorAll('.yt-dlp-dropdown').forEach(d => d.classList.remove('show'));
      if (!isExpanded) dropdown.classList.add('show');
    });

    container.appendChild(button);
    container.appendChild(dropdown);
    placeContainer(container, anchor, tier, SITE.anchorMode || 'after');
  }

  function createDropdown() {
    const dropdown = document.createElement('div');
    dropdown.className = 'yt-dlp-dropdown';
    dropdown.addEventListener('click', e => e.stopPropagation());

    const fragment = document.createDocumentFragment();

    const customBtn = document.createElement('button');
    customBtn.className = 'yt-dlp-option custom-cmd';
    customBtn.innerHTML = `<span>⚙️ Run Custom Command</span>`;
    customBtn.addEventListener('click', () => {
        dropdown.classList.remove('show');
        handleQualitySelect('custom');
    });
    fragment.appendChild(customBtn);

    // FEATURE GATING: an audio-only site (e.g. SoundCloud) skips straight to
    // an audio-only option list; a site with quality2160/1440 disabled just
    // omits those two entries instead of offering a resolution yt-dlp can't
    // actually get there.
    const allQualities = [
      { value: 'audio', label: '🎵 Audio Only', always: true },
      { value: '2160', label: '4K (2160p)', flag: 'quality2160' },
      { value: '1440', label: '2K (1440p)', flag: 'quality1440' },
      { value: '1080', label: 'HD (1080p)', default: true, always: true },
      { value: '720', label: 'HD (720p)', always: true },
      { value: '480', label: 'SD (480p)', always: true },
      { value: '360', label: 'SD (360p)', always: true },
    ];

    const qualities = SITE.audioOnly
      ? [{ value: 'audio', label: '🎵 Best Available Audio', default: true }]
      : allQualities.filter(q => q.always || SITE.features[q.flag]);

    qualities.forEach(q => {
      const btn = document.createElement('button');
      btn.className = 'yt-dlp-option';
      btn.innerHTML = `<span class="option-label">${q.label}</span>${q.default ? '<span class="option-badge">Default</span>' : ''}`;

      btn.addEventListener('click', () => {
        dropdown.classList.remove('show');
        handleQualitySelect(q.value);
      });
      fragment.appendChild(btn);
    });

    fragment.appendChild(createSeparator());

    const togglesContainer = document.createElement('div');
    togglesContainer.className = 'yt-dlp-toggles';

    const buildToggle = (id, label, storageKey) => {
        const lbl = document.createElement('label');
        lbl.className = 'yt-dlp-toggle-label';
        lbl.innerHTML = `<input type="checkbox" id="${id}"><span class="toggle-text">${label}</span>`;
        const cb = lbl.querySelector('input');
        chrome.storage.sync.get([storageKey], res => { if (res[storageKey]) cb.checked = true; });
        cb.addEventListener('change', e => chrome.storage.sync.set({ [storageKey]: e.target.checked }));
        return lbl;
    };

    const audioContainer = document.createElement('div');
    audioContainer.className = 'yt-dlp-input-container';
    audioContainer.innerHTML = `<label>Audio Format</label><select id="float-audio-format"><option value="mp3">MP3</option><option value="flac">FLAC</option><option value="wav">WAV</option><option value="m4a">M4A</option></select>`;
    const audioSelect = audioContainer.querySelector('select');
    chrome.storage.sync.get(['audioFormat'], res => { if(res.audioFormat) audioSelect.value = res.audioFormat; });
    audioSelect.addEventListener('change', e => chrome.storage.sync.set({ audioFormat: e.target.value }));
    togglesContainer.appendChild(audioContainer);

    // FEATURE GATING: subtitles are a YouTube-heavy feature (most other
    // sites either have no subtitle tracks yt-dlp can pull, or only
    // auto-captions inconsistently) - hide the toggle where it'd just fail.
    if (SITE.features.subtitles) {
      togglesContainer.appendChild(buildToggle('float-subs', 'Embed Subtitles', 'embedSubs'));
    }

    const cropToggle = buildToggle('float-crop', 'Crop Video section', 'useCrop');
    togglesContainer.appendChild(cropToggle);

    const timeContainer = document.createElement('div');
    timeContainer.className = 'yt-dlp-input-container';
    timeContainer.style.display = 'none';
    timeContainer.innerHTML = `
        <div class="yt-dlp-time-row">
            <input type="text" id="float-start-time" placeholder="Start (MM:SS)">
            <input type="text" id="float-end-time" placeholder="End (MM:SS)">
        </div>
    `;
    const startBox = timeContainer.querySelector('#float-start-time');
    const endBox = timeContainer.querySelector('#float-end-time');

    cropToggle.querySelector('input').addEventListener('change', e => {
        timeContainer.style.display = e.target.checked ? 'block' : 'none';
    });
    togglesContainer.appendChild(timeContainer);

    ['keydown', 'keyup', 'keypress'].forEach(eventType => {
        startBox.addEventListener(eventType, e => e.stopPropagation());
        endBox.addEventListener(eventType, e => e.stopPropagation());
    });

    // FEATURE GATING: "Full Playlist" refers specifically to a YouTube
    // playlist attached to this video - not applicable anywhere else in
    // the registry today. The new per-channel "Download all uploads"
    // button (injectChannelButton) is the multi-site equivalent.
    if (SITE.features.playlist) {
      const plToggle = buildToggle('float-playlist', 'Full Playlist', 'downloadPlaylist');
      togglesContainer.appendChild(plToggle);

      const plInputContainer = document.createElement('div');
      plInputContainer.className = 'yt-dlp-input-container';
      plInputContainer.innerHTML = `<input type="text" id="float-playlist-items" placeholder="e.g. 1-5, 8"><div class="helper-text">Specific videos (optional)</div>`;
      const playlistInputBox = plInputContainer.querySelector('input');

      chrome.storage.sync.get(['downloadPlaylist', 'playlistItems'], res => {
          if (!res.downloadPlaylist) plInputContainer.style.display = 'none';
          if (res.playlistItems) playlistInputBox.value = res.playlistItems;
      });

      plToggle.querySelector('input').addEventListener('change', e => {
          plInputContainer.style.display = e.target.checked ? 'block' : 'none';
      });

      ['keydown', 'keyup', 'keypress'].forEach(eventType => playlistInputBox.addEventListener(eventType, e => e.stopPropagation()));

      let saveTimeout;
      playlistInputBox.addEventListener('input', e => {
          clearTimeout(saveTimeout);
          saveTimeout = setTimeout(() => chrome.storage.sync.set({ playlistItems: e.target.value.trim() }), 500);
      });
      togglesContainer.appendChild(plInputContainer);
    }

    togglesContainer.appendChild(buildToggle('float-cookies', 'Bypass Age & Bot Lock', 'useCookies'));

    fragment.appendChild(togglesContainer);
    dropdown.appendChild(fragment);

    document.addEventListener('click', () => dropdown.classList.remove('show'));
    return dropdown;
  }

  function createChannelDropdown() {
    const dropdown = document.createElement('div');
    dropdown.className = 'yt-dlp-dropdown';
    dropdown.addEventListener('click', e => e.stopPropagation());

    const fragment = document.createDocumentFragment();

    const warning = document.createElement('div');
    warning.className = 'yt-dlp-input-container yt-dlp-channel-warning';
    warning.innerHTML = `<div class="helper-text" style="text-align:left;">This queues <b>every upload</b> on this ${SITE.label} page. It paces requests automatically to avoid rate limits, skips videos already downloaded on repeat runs, and won't stop on individual broken/private videos.</div>`;
    fragment.appendChild(warning);

    // Sites that can list a page's items from the DOM get a "scroll first" option: profile pages lazy-load, so only what has been scrolled
    // into view exists in the page. Off by default (yt-dlp's own profile extractor doesn't need it); it makes the direct-link fallback complete.
    if (SITE.collectChannelItemUrls) {
      const lbl = document.createElement('label');
      lbl.className = 'yt-dlp-toggle-label';
      lbl.innerHTML = `<input type="checkbox" id="channel-load-all"><span class="toggle-text">Scroll the page first to load every upload</span>`;
      const cb = lbl.querySelector('input');
      chrome.storage.sync.get(['channelLoadAll'], (res) => { if (res.channelLoadAll) cb.checked = true; });
      cb.addEventListener('change', (e) => chrome.storage.sync.set({ channelLoadAll: e.target.checked }));
      fragment.appendChild(lbl);
    }

    const qualities = SITE.audioOnly
      ? [{ value: 'audio', label: '🎵 Best Available Audio', default: true }]
      : [
          { value: '1080', label: 'HD (1080p)', default: true },
          { value: '720', label: 'HD (720p)' },
          { value: 'audio', label: '🎵 Audio Only' },
        ];

    qualities.forEach(q => {
      const btn = document.createElement('button');
      btn.className = 'yt-dlp-option';
      btn.innerHTML = `<span class="option-label">${q.label}</span>${q.default ? '<span class="option-badge">Default</span>' : ''}`;
      btn.addEventListener('click', () => {
        dropdown.classList.remove('show');
        handleChannelDownload(q.value);
      });
      fragment.appendChild(btn);
    });

    dropdown.appendChild(fragment);
    document.addEventListener('click', () => dropdown.classList.remove('show'));
    return dropdown;
  }

  function createSeparator() {
      const sep = document.createElement('div');
      sep.className = 'yt-dlp-separator';
      return sep;
  }

  function sanitizePlaylistItems(rawInput) {
      return rawInput.toLowerCase().replace(/\s+(to|through)\s+/g, '-').replace(/[^0-9,\-]/g, '').replace(/,+/g, ',').replace(/(^,)|(,$)/g, '');
  }

  async function handleQualitySelect(resolution) {
    const wantsSubs = document.getElementById('float-subs')?.checked || false;
    const wantsPlaylist = document.getElementById('float-playlist')?.checked || false;
    const wantsCookies = document.getElementById('float-cookies')?.checked || false;
    const wantsItems = document.getElementById('float-playlist-items')?.value.trim() || '';

    const isCropped = document.getElementById('float-crop')?.checked || false;
    const sTime = document.getElementById('float-start-time')?.value.trim() || '';
    const eTime = document.getElementById('float-end-time')?.value.trim() || '';

    try {
      let feedUrl;
      if (SITE.feedStyle) {
        feedUrl = await pendingFeedPromise;
        if (!feedUrl) throw new Error(unresolvedMessage());
      }
      const sent = await launchDownload(resolution, wantsSubs, wantsPlaylist, wantsCookies, wantsItems, isCropped, sTime, eTime, feedUrl);

      // AUTO-UNCHECK FIX: Visually clear situational checkboxes. Subtitles are asked for per download, so they go off again;
      // "Bypass Age & Bot Lock" is a standing choice and stays on until the user turns it off.
      const subsToggle = document.getElementById('float-subs');
      const playlistToggle = document.getElementById('float-playlist');
      const cropToggle = document.getElementById('float-crop');
      const startInput = document.getElementById('float-start-time');
      const endInput = document.getElementById('float-end-time');

      if (subsToggle) subsToggle.checked = false;

      if (playlistToggle) {
          playlistToggle.checked = false;
          const plInputContainer = document.getElementById('float-playlist-items')?.parentElement;
          if (plInputContainer) plInputContainer.style.display = 'none';
      }

      if (cropToggle) {
          cropToggle.checked = false;
          const timeContainer = document.querySelector('.yt-dlp-time-row')?.parentElement;
          if (timeContainer) timeContainer.style.display = 'none';
      }

      if (startInput) startInput.value = '';
      if (endInput) endInput.value = '';

      chrome.storage.sync.set({
          embedSubs: false,
          downloadPlaylist: false,
          useCrop: false
      });

      // Through Native Messaging the app does not pop up (that was a side effect of Chrome opening it for the ytdlp:// link).
      showToast(sent && sent.native ? 'Sent to YT Downloader Pro.' : 'Download started! Check the application.');
    } catch (error) {
      showToast(`Error: ${error.message}`, 'error');
    }
  }

  async function launchDownload(resolution, wantsSubs, wantsPlaylist, wantsCookies, playlistItems, isCropped, sTime, eTime, urlOverride) {
    const videoUrl = (urlOverride || window.location.href).split('&')[0];
    const prefs = await chrome.storage.sync.get(['savePath', 'concurrentDownloads', 'customCommand', 'audioFormat', 'flagMetadata', 'flagThumbnail', 'flagSponsor', 'compatMode']);

    if (resolution === 'custom') {
        const rawCustom = prefs.customCommand ? prefs.customCommand.trim() : '';
        let finalCustom = rawCustom ? rawCustom : 'yt-dlp';
        if (!finalCustom.includes(videoUrl)) finalCustom += ` "${videoUrl}"`;
        return await executeFinalCommand(finalCustom, wantsCookies);
    }

    let saveDir = prefs.savePath ? prefs.savePath.trim().replace(/[/\\]$/, '') + '\\' : '~/Downloads/YTDownloaderPro/';
    saveDir = saveDir.replace(/\\/g, '\\\\');
    const speed = prefs.concurrentDownloads || '4';
    const audioFmt = prefs.audioFormat || 'mp3';

    let fmt;
    if (resolution === 'audio') {
        let quality = audioFmt === 'flac' || audioFmt === 'wav' ? '' : '--audio-quality 0';
        fmt = { f: 'ba', opt: `--extract-audio --audio-format ${audioFmt} ${quality}`.trim(), ext: audioFmt };
    } else if (resolution === '1440' || resolution === '2160') {
        fmt = { f: `bv*[height<=${resolution}]+ba/b[height<=${resolution}]/bv*+ba/b`, opt: '--merge-output-format mkv', ext: 'mkv' };
    } else {
        fmt = { f: `bv*[height<=${resolution}]+ba/b[height<=${resolution}]/bv*+ba/b`, opt: '--merge-output-format mp4', ext: 'mp4' };
    }

    const resLabel = resolution === 'audio' ? 'Audio' : `${resolution}p`;

    let cropperCmd = '';
    // FEATURE GATING: crop relies on --download-sections, which needs a
    // seekable, on-demand format - fine for VOD-style content across every
    // site in the registry, so no per-site gate needed beyond the toggle
    // itself already being hidden where it wouldn't apply.
    if (isCropped && (sTime || eTime)) {
        const startSec = sTime ? sTime : '00:00:00';
        const endSec = eTime ? eTime : 'inf';
        // --force-keyframes-at-cuts re-encodes the whole clip. Sites that stream HLS (Twitch) opt out: for a live stream the re-encode ran at ~0.1x
        // realtime (an 8-minute wait for 1 minute of video, MPEG-2 output, dropped segments). Without it ffmpeg stream-copies: instant, lossless,
        // and the cut snaps to the nearest keyframe (a second or two on Twitch).
        cropperCmd = `--download-sections "*${startSec}-${endSec}" ${SITE.cropKeyframeCuts === false ? '' : '--force-keyframes-at-cuts '}`;
    }

    const subCmd = (wantsSubs && resolution !== 'audio' && SITE.features.subtitles)
        ? '--write-subs --write-auto-subs --embed-subs --sub-langs "en,en-orig,en-US,en-GB"  '
        : '';

    let plCmd = '--no-playlist ';
    if (wantsPlaylist && SITE.features.playlist) {
        plCmd = '--yes-playlist ';
        if (playlistItems) {
            const clean = sanitizePlaylistItems(playlistItems);
            if (clean) plCmd += `--playlist-items "${clean}" `;
        }
    }

    const metaFlag = (prefs.flagMetadata === true && SITE.features.metadata) ? '--embed-metadata' : '';

    const thumbFlag = (prefs.flagThumbnail !== false && SITE.features.thumbnail && fmt.ext !== 'wav')
        ? '--embed-thumbnail'
        : '';

    const sponsorFlag = (prefs.flagSponsor === true && SITE.features.sponsorBlock) ? '--sponsorblock-remove all' : '';

    const compatFlag = (prefs.compatMode === true && SITE.features.compatMode) ? '-S "vcodec:h264,res,acodec:m4a"' : '';

    // A clip, a SponsorBlock-cut copy or an H.264 re-encode must not share a file name with the plain download, or yt-dlp skips it
    // as "already downloaded". The tag goes before the resolution label (the host reads the label from the end of the name).
    const nameTag = ytdlpNameTag({ cropped: !!cropperCmd, cropStart: sTime, cropEnd: eTime, sponsor: !!sponsorFlag, compat: !!compatFlag && resolution !== 'audio' });

    const outTemplate = wantsPlaylist && SITE.features.playlist
      ? `-o "${saveDir}%(playlist_title)s/%(playlist_index)03d_%(title)s${nameTag}_${resLabel}.${fmt.ext}"`
      : `-o "${saveDir}%(title)s${uniqueSuffix(videoUrl)}${nameTag}_${resLabel}.${fmt.ext}"`;

    const command = ['yt-dlp', '-f', `"${fmt.f}"`, compatFlag, fmt.opt, `-N ${speed}`, cropperCmd, subCmd, plCmd, sponsorFlag, '--restrict-filenames', metaFlag, thumbFlag, '--no-warnings', '--progress', outTemplate, `"${videoUrl}"`].filter(Boolean).join(' ');

    // Native Messaging first (step 2.5). A save folder chosen in the extension is only honored by the ytdlp:// path for now: the app
    // uses its own download-folder setting, so with a folder set here the link path keeps doing exactly what it did.
    const native = (prefs.savePath && prefs.savePath.trim()) ? null : {
        urls: [videoUrl],
        options: ytdlpNativeVideoOptions(SITE, {
            resolution, wantsSubs, wantsPlaylist, isCropped, sTime, eTime, prefs,
            playlistItems: playlistItems ? sanitizePlaylistItems(playlistItems) : ''
        })
    };

    return await executeFinalCommand(command, wantsCookies, native);
  }

  // --- Channel / profile bulk download ---

  // Sites whose captions repeat (TikTok) get the video id in the filename so two videos never overwrite/skip each other.
  // The id is written out literally and "%(title)s" stays untouched, because the host builds its placeholder title from that exact token.
  function uniqueSuffix(url) {
    return ytdlpUniqueSuffix(SITE, url);
  }

  function slugForArchive(url) {
    return url.replace(/^https?:\/\//, '').replace(/[^\w.-]+/g, '_').replace(/^_+|_+$/g, '').slice(0, 80) || 'channel';
  }

  /** Max characters of yt-dlp command we are willing to push through one ytdlp:// link (see handleChannelDownload). */
  const CHANNEL_COMMAND_BUDGET = 6000;

  /** Max item links in a native channel job: the protocol allows 500 URLs, and one of them is the channel page itself. */
  const NATIVE_CHANNEL_MAX_ITEMS = 499;

  /**
   * Profile pages lazy-load: only the items scrolled into view exist in the DOM. Scroll to the bottom until the count of items stops
   * growing (or a cap is hit), then put the page back where the user was. Bounded by item count and time, and it logs what happened.
   */
  async function loadAllChannelItems() {
    const startY = window.scrollY, t0 = Date.now();
    const count = () => SITE.collectChannelItemUrls().length;
    let last = -1, lastChange = Date.now();
    showToast('Loading every upload - scrolling this page...');
    while (Date.now() - t0 < 90000) {
      const n = count();
      if (n >= 400) break;
      if (n !== last) { last = n; lastChange = Date.now(); }
      else if (Date.now() - lastChange > 3500) break; // nothing new for 3.5s: that's all of them
      window.scrollTo({ top: document.documentElement.scrollHeight, behavior: 'instant' });
      await new Promise((r) => setTimeout(r, 400));
    }
    window.scrollTo({ top: startY, behavior: 'instant' });
    ytdlpLog('info', 'content', 'Scrolled to load channel items', { site: SITE.id, found: last, ms: Date.now() - t0 });
  }

  async function handleChannelDownload(resolution) {
    const confirmed = window.confirm(
      `Download every upload from this ${SITE.label} page?\n\n` +
      `This can take a long time and use significant disk space and bandwidth. ` +
      `Requests are paced automatically and already-downloaded videos are skipped on repeat runs.`
    );
    if (!confirmed) return;

    try {
      const prefs = await chrome.storage.sync.get(['savePath', 'concurrentDownloads', 'audioFormat', 'flagMetadata', 'flagThumbnail', 'compatMode', 'channelLoadAll']);

      let saveDir = prefs.savePath ? prefs.savePath.trim().replace(/[/\\]$/, '') + '\\' : '~/Downloads/YTDownloaderPro/';
      saveDir = saveDir.replace(/\\/g, '\\\\');
      const speed = prefs.concurrentDownloads || '4';
      const audioFmt = prefs.audioFormat || 'mp3';

      let fmt;
      if (resolution === 'audio') {
        fmt = { f: 'ba', opt: `--extract-audio --audio-format ${audioFmt}`, ext: audioFmt };
      } else {
        fmt = { f: `bv*[height<=${resolution}]+ba/b[height<=${resolution}]/bv*+ba/b`, opt: '--merge-output-format mp4', ext: 'mp4' };
      }
      const resLabel = resolution === 'audio' ? 'Audio' : `${resolution}p`;

      const channelUrl = SITE.channelUrlForCommand
        ? SITE.channelUrlForCommand(window.location.href)
        : window.location.href;

      // Direct links to the items already loaded in the page, as a safety net next to the profile URL (see sites.js collectChannelItemUrls).
      let itemUrls = [];
      if (SITE.collectChannelItemUrls) {
        if (prefs.channelLoadAll) await loadAllChannelItems();
        itemUrls = SITE.collectChannelItemUrls();
      }

      const archiveFile = `${saveDir}${slugForArchive(channelUrl)}.archive.txt`;
      const metaFlag = (prefs.flagMetadata === true) ? '--embed-metadata' : '';
      const thumbFlag = (prefs.flagThumbnail !== false && fmt.ext !== 'wav') ? '--embed-thumbnail' : '';
      const compatFlag = (prefs.compatMode === true && SITE.features.compatMode) ? '-S "vcodec:h264,res,acodec:m4a"' : '';
      // Keep the exact "%(title)s" token: the host's title placeholder logic looks for exactly that text
      const nameTemplate = SITE.uniqueFilenames ? '%(title)s_%(id)s' : '%(title)s';

      // SAFETY RAILS for bulk/channel jobs (see Stage 1 research):
      //  --yes-playlist + --ignore-errors: one broken/private video doesn't kill the batch - and if the FIRST url (the profile) fails
      //    outright, yt-dlp carries on with the direct links after it instead of giving up
      //  --download-archive: re-runs only fetch new uploads, not everything again (also makes profile + direct links never download twice)
      //  --sleep-requests/--sleep-interval/--max-sleep-interval: paces requests to
      //    avoid tripping bot-detection/rate limits on a bulk pull
      const base = [
        'yt-dlp', '--yes-playlist', '--ignore-errors',
        '-f', `"${fmt.f}"`, compatFlag, fmt.opt, `-N ${speed}`,
        '--sleep-requests 1', '--sleep-interval 5', '--max-sleep-interval 15',
        `--download-archive "${archiveFile}"`,
        '--restrict-filenames', metaFlag, thumbFlag, '--no-warnings', '--progress',
        `-o "${saveDir}%(channel,uploader)s/${nameTemplate}_${resLabel}.${fmt.ext}"`,
      ].filter(Boolean).join(' ');

      // The whole command travels inside one ytdlp:// link, and very long links risk being cut off on the way to the host - so the
      // direct links are capped. Re-running continues where it left off (the archive skips what's done).
      let used = base.length + channelUrl.length + 3;
      const included = [];
      for (const u of itemUrls) {
        if (used + u.length + 3 > CHANNEL_COMMAND_BUDGET) break;
        included.push(u); used += u.length + 3;
      }
      const command = [base, `"${channelUrl}"`, ...included.map((u) => `"${u}"`)].join(' ');
      ytdlpLog('info', 'content', 'Channel download requested', { site: SITE.id, resolution, channelUrl, loadAll: !!prefs.channelLoadAll, itemsFound: itemUrls.length, itemsIncluded: included.length, commandChars: command.length });

      // Native path: no link-length budget, so far more of the loaded item links can go along (the protocol allows 500 URLs in all).
      const nativeItems = itemUrls.filter((u) => u.length <= 2048).slice(0, NATIVE_CHANNEL_MAX_ITEMS);
      const native = (prefs.savePath && prefs.savePath.trim()) ? null : {
        urls: [channelUrl, ...nativeItems],
        options: ytdlpNativeChannelOptions(SITE, { resolution, prefs, archiveName: slugForArchive(channelUrl) })
      };

      const sent = await executeFinalCommand(command, false, native);
      const addedCount = sent.native ? nativeItems.length : included.length;
      showToast(itemUrls.length > addedCount
        ? `Channel download started! (${addedCount} of ${itemUrls.length} loaded videos added as a backup - run again later to continue.)`
        : 'Channel download started! Check the application.');
    } catch (error) {
      ytdlpLog('error', 'content', 'Channel download failed to start', { site: SITE.id, error: String(error && error.message || error) });
      showToast(`Error: ${error.message}`, 'error');
    }
  }

  /**
   * Hands a download to the app. With `native` ({urls, options}) it goes through Native Messaging first (no browser prompt, errors come back
   * as a toast); if the host is not installed, not reachable, or refuses the request, the SAME download goes out as a ytdlp:// link as before.
   * Returns { native: true } when the app took it through Native Messaging.
   */
  async function executeFinalCommand(command, wantsCookies, native) {
      if (native) {
          let result = null;
          try {
              result = await chrome.runtime.sendMessage({
                  action: 'native_download', site: SITE.id, urls: native.urls, options: native.options,
                  wantsCookies: !!(wantsCookies || SITE.alwaysCookies), userAgent: navigator.userAgent
              });
          } catch (e) { /* background asleep or unreachable: fall back below */ }

          let legacyFallback = true;
          try { legacyFallback = (await chrome.storage.sync.get('legacyFallback')).legacyFallback !== false; } catch (e) { /* keep the default */ }
          const outcome = ytdlpNativeOutcome(result, legacyFallback);
          if (outcome.action === 'done') return { native: true };
          if (outcome.action === 'error') throw new Error(outcome.message);
          ytdlpLog('warn', 'content', 'Native host not used; falling back to ytdlp://', { reason: result && result.reason, rejected: !!(result && result.rejected) });
      }

      let encoded = btoa(unescape(encodeURIComponent(command)));
      if (wantsCookies || SITE.alwaysCookies) { // alwaysCookies: the site's downloads don't work anonymously (Vimeo)
          const cookies = await new Promise((resolve, reject) => {
              chrome.runtime.sendMessage({ action: "get_cookies", site: SITE.id }, (response) => {
                  if (chrome.runtime.lastError) {
                      return reject(new Error("Cookie mapping failed. Please refresh."));
                  }
                  resolve(response);
              });
          });
          if (cookies) encoded += `||${cookies}||${btoa(unescape(encodeURIComponent(navigator.userAgent)))}`; // 3rd part = browser User-Agent, so the session isn't flagged for a UA mismatch
      }

      const protocolUrl = `ytdlp://${encodeURIComponent(encoded)}`;

      const iframe = document.createElement('iframe');
      iframe.src = protocolUrl;
      iframe.style.display = 'none';
      document.body.appendChild(iframe);

      setTimeout(() => iframe.remove(), 4000);
      return { native: false };
  }

  function showToast(msg, type = 'success') {
    const existing = document.querySelector('.yt-dlp-toast');
    if (existing) existing.remove();
    const t = document.createElement('div');
    t.className = `yt-dlp-toast ${type}`; t.textContent = msg;
    document.body.appendChild(t);
    requestAnimationFrame(() => t.classList.add('show'));
    setTimeout(() => { t.classList.remove('show'); setTimeout(() => t.remove(), 300); }, 3000);
  }

})();