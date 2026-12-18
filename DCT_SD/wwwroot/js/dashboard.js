// Wires the Dashboard page's RD Code filter (searchable combobox, same shared widget used
// elsewhere in this app) and the statistics table's periodic live-refresh (no SignalR/WebSockets
// anywhere in this app - plain polling is the only option, matching the spec's "without
// requiring the user to refresh the Dashboard page").
(function () {
  'use strict';

  var LIVE_REFRESH_INTERVAL_MS = 20000;
  // STEP 12 (2026-12-09 Dashboard review) - shorter than the interval above, so a hung/stalled
  // refresh request can never permanently block every later tick (see refreshInFlight below).
  var LIVE_REFRESH_TIMEOUT_MS = 15000;

  // STEP 13 (2026-12-09 Dashboard review) - list-page.js's pushState-based URL updates (Search/
  // Clear/pagination/page-size) never register a popstate listener anywhere in the app, so Browser
  // Back/Forward only moved the address bar: the RD Code combobox/hidden select, the committed
  // filter, and the displayed table/cards were left showing whatever was on screen before the
  // navigation. A full reload on Back/Forward is the simplest correct fix - it re-runs Index's own
  // server-rendered initial state (combobox selected option, paginated table, cards) exactly as a
  // fresh navigation would, for every piece at once. This can never loop or fire on the page's own
  // Search/Clear/pagination/page-size actions - window.history.pushState (used by all of them,
  // via list-page.js) does not itself raise popstate; only actual Back/Forward/history traversal
  // does. Normal automatic refresh (liveRefresh below) is untouched and keeps using its existing
  // AJAX mechanism - this handler only ever runs for explicit Back/Forward navigation.
  window.addEventListener('popstate', function () {
    window.location.reload();
  });

  document.addEventListener('DOMContentLoaded', function () {
    var select = document.getElementById('dashboardRdCodeSelect');
    var host = document.getElementById('dashboardRdCodeComboboxHost');
    if (select && host && window.DctSearchableCombobox) {
      // allowFreeText (spec, 2026-12-05): an entered RD Code that matches nothing configured must
      // still be submitted as typed, so the table can show "No records found" - see
      // searchable-combobox.js's own comment on this option.
      host.appendChild(window.DctSearchableCombobox.create(select, { placeholder: 'Search RD Code', minWidth: '220px', maxWidth: '260px', allowFreeText: true }));
      host.appendChild(select);
    }

    var card = document.getElementById('dashboardStatsCard');
    // #dashboard-summary (Summary Cards/Record Type Charts/Top Registry Offices, _StatsSummary.cshtml)
    // is currently commented out of Index.cshtml/_LiveRefresh.cshtml - summaryContainer is
    // therefore expected to be null. Every summaryContainer-dependent block below is guarded
    // accordingly, so the RD Code combobox, Search/Clear, pagination and automatic refresh of the
    // results table all keep working exactly as before with no summary section present.
    var summaryContainer = document.getElementById('dashboard-summary');
    var resultsContainer = document.getElementById('dashboard-results');
    var liveRefreshUrl = card ? card.getAttribute('data-dashboard-live-refresh-url') : null;
    if (!card || !resultsContainer || !liveRefreshUrl) return;

    // STEP 15 (2026-12-17, Summary Cards and Charts) - Record Type selector (Folder/Entry
    // Record/Images) for the two Record Type-specific charts in _StatsSummary.cshtml. The
    // selected Record Type is tracked in this closure variable, NOT in the DOM, because
    // liveRefresh (below) replaces summaryContainer's entire innerHTML on every tick - anything
    // stored only on the old DOM nodes (a class, a data attribute) would be destroyed along with
    // them. A SINGLE delegated click listener is attached to summaryContainer itself (never
    // replaced - only its CHILDREN are swapped), so this never needs to be re-wired after a
    // refresh and can never accumulate duplicate listeners the way re-attaching one per button
    // on every tick would. applyRecordTypeSelection() re-applies the remembered selection to
    // whatever panels/tabs currently exist in the DOM - called once now (for the initial
    // server-rendered markup) and again after every successful liveRefresh apply below, so a
    // selected Record Type survives an automatic refresh instead of resetting to the server's
    // own default (client requirement, section 10).
    var selectedRecordType = 'Folder';

    function applyRecordTypeSelection() {
      if (!summaryContainer) return;
      var tabs = summaryContainer.querySelectorAll('[data-record-type-tab]');
      for (var i = 0; i < tabs.length; i++) {
        var isActive = tabs[i].getAttribute('data-record-type-tab') === selectedRecordType;
        tabs[i].classList.toggle('is-active', isActive);
        tabs[i].setAttribute('aria-selected', isActive ? 'true' : 'false');
      }
      var panels = summaryContainer.querySelectorAll('[data-record-type-panel]');
      for (var j = 0; j < panels.length; j++) {
        panels[j].hidden = panels[j].getAttribute('data-record-type-panel') !== selectedRecordType;
      }
    }

    if (summaryContainer) {
      summaryContainer.addEventListener('click', function (e) {
        var tab = e.target.closest ? e.target.closest('[data-record-type-tab]') : null;
        if (!tab) return;
        selectedRecordType = tab.getAttribute('data-record-type-tab');
        applyRecordTypeSelection();
      });
    }

    // STEP 13 (2026-12-10 Dashboard review) - the initial server-rendered page load is itself a
    // response that may have been clamped/normalized (e.g. a stale bookmark's pageNumber, or an
    // unsupported pageSize) - reconcile the URL against it once up front, the same way every later
    // user-driven/automatic response does below.
    if (window.DctListPage && window.DctListPage.syncPageStateToUrl) {
      window.DctListPage.syncPageStateToUrl(resultsContainer);
    }

    // STEP 12 (2026-12-09 Dashboard review) - reliable staleness detection. The query string alone
    // (window.location.search) is NOT sufficient: it can cycle back to a PREVIOUS value (e.g. RD
    // 004 -> RD 005 -> RD 004), which would make an old, already-superseded response for the FIRST
    // RD 004 selection look "current" again by string comparison alone. Instead, track how many
    // times EITHER live container has actually been replaced (by list-page.js's own user-driven
    // pagination/filter/page-size actions, OR by a previous liveRefresh tick) since a given
    // liveRefresh request started - if that count has moved at all by the time the response
    // arrives, something newer has already landed, so this response is unconditionally stale and
    // must be discarded, regardless of what the query string currently reads.
    //
    // Purely observational (MutationObserver), never calls setAttribute/removeAttribute on
    // anything list-page.js itself owns (aria-busy) - so this can never interfere with, or
    // accidentally clear, busy state a concurrent user-driven request owns.
    var domGeneration = 0;
    if (window.MutationObserver) {
      var bumpGeneration = function () { domGeneration++; };
      if (summaryContainer) new MutationObserver(bumpGeneration).observe(summaryContainer, { childList: true });
      new MutationObserver(bumpGeneration).observe(resultsContainer, { childList: true });
    }

    // Sync once against the initial server-rendered markup (matches the server's own default
    // Record Type, so this is a no-op on a normal load, but keeps JS state and DOM state
    // consistent by construction rather than by coincidence).
    applyRecordTypeSelection();

    // Our OWN private in-flight flag - deliberately never the shared aria-busy attribute
    // list-page.js owns (see above) - guards only against two overlapping liveRefresh fetches of
    // our own stacking if one tick's request is still pending when the next interval fires.
    var refreshInFlight = false;

    // STEP 12 verification round (2026-12-09) - a response is applied only when all EXPECTED
    // fragments are present and well-formed (an unexpected/partial response must leave every
    // currently displayed section untouched, never apply just one and silently skip the other).
    // summaryFragment is optional: #dashboard-summary is currently commented out of the server
    // views (see summaryContainer above), so a response legitimately never contains it.
    function extractFragments(html) {
      var parsed = new DOMParser().parseFromString(html, 'text/html');
      var summaryFragment = parsed.getElementById('dashboard-summary');
      var resultsFragment = parsed.getElementById('dashboard-results');
      return resultsFragment ? { summaryFragment: summaryFragment, resultsFragment: resultsFragment } : null;
    }

    // Re-fetches the SAME page/filter the user is currently looking at - list-page.js already
    // keeps window.location.search in sync with every pagination click, page-size change, and
    // filter Search/Clear (via pushState), so simply re-appending the current query string here
    // is enough to preserve the user's page/filter across every refresh tick, with no separate
    // state to track.
    function liveRefresh() {
      // Courtesy skip only - a mid-flight user action (pagination/filter/page-size) already owns
      // aria-busy via list-page.js's own fetchAndSwap. Never block or delay the user's own
      // action in response - this only ever skips OUR OWN tick, so a refresh never prevents the
      // user from searching or paginating; the next tick 20s later will pick up whatever the user
      // left behind anyway.
      if (resultsContainer.getAttribute('aria-busy') === 'true') return;
      if (refreshInFlight) return;

      refreshInFlight = true;
      var generationAtStart = domGeneration;
      // Captured once, used both to build the request URL below and to re-check at apply time -
      // pushState (list-page.js) runs SYNCHRONOUSLY the instant the user commits a new
      // selection, well before that selection's own fetch can resolve, so this is a faster signal
      // than domGeneration for exactly that moment: the user has already moved on, even though no
      // new response has been applied (no DOM mutation yet) to bump domGeneration.
      var requestedQuery = window.location.search;

      var controller = window.AbortController ? new AbortController() : null;
      var timeoutId = controller
        ? setTimeout(function () { controller.abort(); }, LIVE_REFRESH_TIMEOUT_MS)
        : null;

      fetch(liveRefreshUrl + requestedQuery, {
        headers: { 'X-Requested-With': 'XMLHttpRequest' },
        signal: controller ? controller.signal : undefined,
        cache: 'no-store',
      })
        .then(function (r) {
          // Same contract as every other AJAX caller in the app (list-page.js, modal-loader.js,
          // etc.) - a 401/403 redirects the whole browser to the login/access-denied page before
          // this ever reads the response body, so login-page HTML is never read, parsed, or
          // inserted into the Dashboard. The app's own auth challenge (Program.cs OnChallenge/
          // OnForbidden) returns this raw 401/403 - never a redirect - specifically because this
          // request carries the X-Requested-With header above, so a transparent fetch()-followed
          // redirect landing on a 200 OK login page can never happen for this call either.
          if (window.handleUnauthenticatedAjax && window.handleUnauthenticatedAjax(r)) return null;
          return r.ok ? r.text() : null;
        })
        .then(function (html) {
          if (html === null) return;

          // Apply only when ALL of the following still hold, re-checked fresh right before
          // touching the DOM (JS's single-threaded execution means nothing can change between
          // this check and the innerHTML assignments right after it):
          //  1. No other response (ours or a user-driven one) has already replaced either
          //     container since this request started.
          //  2. The committed query string is still exactly what this request was made for (the
          //     user hasn't already moved on to a different RD/page, even if that newer request's
          //     own response hasn't landed yet).
          //  3. No user-driven request is currently active (aria-busy) - if one is, its own
          //     response is necessarily newer/more authoritative and will land shortly; applying
          //     this older one now would only be immediately overwritten, or left incorrectly on
          //     screen if that newer request fails.
          if (domGeneration !== generationAtStart) return;
          if (window.location.search !== requestedQuery) return;
          if (resultsContainer.getAttribute('aria-busy') === 'true') return;

          var fragments = extractFragments(html);
          if (!fragments) return; // invalid/unexpected response - preserve both sections as-is
          if (summaryContainer && fragments.summaryFragment) {
            summaryContainer.innerHTML = fragments.summaryFragment.innerHTML;
          }
          resultsContainer.innerHTML = fragments.resultsFragment.innerHTML;

          // Re-apply the remembered Record Type selection to the freshly-rendered summary markup
          // - this innerHTML assignment just destroyed whatever is-active/hidden state the old
          // nodes had, but selectedRecordType itself lives in this closure, not in the DOM, so it
          // survived untouched (client requirement, section 10: a selected Record Type remains
          // selected after automatic refresh).
          applyRecordTypeSelection();

          // STEP 13 (2026-12-10 Dashboard review) - reconcile the URL against this tick's actual
          // PageNumber/PageSize too. Reached only past all three staleness checks above, so a
          // discarded/superseded tick never reaches this line.
          if (window.DctListPage && window.DctListPage.syncPageStateToUrl) {
            window.DctListPage.syncPageStateToUrl(resultsContainer);
          }
        })
        .catch(function () {
          // Network failure, timeout (AbortController above), or an aborted request - silent: the
          // user's last-loaded data just stays on screen, and the next tick tries again.
        })
        .finally(function () {
          if (timeoutId) clearTimeout(timeoutId);
          refreshInFlight = false;
        });
    }

    setInterval(liveRefresh, LIVE_REFRESH_INTERVAL_MS);
  });
})();
