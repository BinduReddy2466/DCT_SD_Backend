// Generic AJAX partial-view swap for filter/search/pagination list screens.
// Usage: a <form data-list-page-form> whose action points at a controller action that
// returns a PartialView (HTML fragment), and a container with a matching
// data-list-page-results="<id>" attribute that the fragment gets swapped into. Pagination
// links inside the results fragment are followed the same way via event delegation, so no
// per-page wiring is needed as pages get added.
(function () {
  'use strict';

  // Generic Bootstrap tooltip init/reinit for any [data-bs-toggle="tooltip"] element inside a
  // container - shared by every list page through swapResults below (client requirement,
  // 2026-11-30, Manual Validation's truncated Entry Number column; harmless no-op for every other
  // list page unless/until they add this same attribute). Disposes any existing instance first so
  // a page swapped back in with the same DOM structure (e.g. Clear, or navigating back to page 1)
  // never ends up with a stale/duplicate tooltip instance attached.
  function initTooltips(container) {
    if (!window.bootstrap) return;
    container.querySelectorAll('[data-bs-toggle="tooltip"]').forEach(function (el) {
      var existing = window.bootstrap.Tooltip.getInstance(el);
      if (existing) existing.dispose();
      new window.bootstrap.Tooltip(el);
    });
  }

  function swapResults(container, html) {
    container.innerHTML = html;
    initTooltips(container);
  }

  // STEP 13 (2026-12-10 Dashboard review) - generic, opt-in URL correction. A page's own results
  // partial may render a [data-list-page-state] marker carrying the ACTUAL PageNumber/PageSize a
  // response was rendered with (after any server-side clamping/validation) - reliable metadata,
  // never parsed off the visible "Page X of Y" text. If present, and it differs from what the
  // committed URL currently says, silently correct just those two query params via
  // history.replaceState: never pushState (no extra back/forward entry), never touches any other
  // query param (so RD Code and its leading zeros, or anything else, pass through untouched),
  // never touches the DOM (so an uncommitted search input is unaffected), and never triggers
  // another fetch/reload/popstate (replaceState does none of those). A container with no marker is
  // a silent no-op, so every page that does not render one (every module except Dashboard today)
  // is completely unaffected.
  function syncPageStateToUrl(container) {
    if (!window.history || !window.history.replaceState) return;
    var marker = container.querySelector('[data-list-page-state]');
    if (!marker) return;

    var actualPageNumber = marker.getAttribute('data-page-number');
    var actualPageSize = marker.getAttribute('data-page-size');
    if (!actualPageNumber || !actualPageSize) return;

    var params = new URLSearchParams(window.location.search);
    var committedPageNumber = params.get('pageNumber') || '1';
    var committedPageSize = params.get('pageSize') || '25';
    if (committedPageNumber === actualPageNumber && committedPageSize === actualPageSize) return;

    params.set('pageNumber', actualPageNumber);
    params.set('pageSize', actualPageSize);
    var query = params.toString();
    window.history.replaceState(window.history.state, '', window.location.pathname + (query ? '?' + query : ''));
  }

  // Shared "From Date"/"To Date" range validation: every date-range filter in the app (Fetch
  // History, Root Source Path History, Empty Folders, Migrations, Users, Manual Validation,
  // Failed Extraction, Reports) names its fields exactly DateFrom/DateTo and submits through this
  // same submitForm(), so one check here covers all of them. Forms with no such fields (the
  // `!from || !to` case) are completely unaffected.
  function hasExactlyOneDate(form) {
    const from = form.querySelector('[name="DateFrom"]');
    const to = form.querySelector('[name="DateTo"]');
    if (!from || !to) return false;
    return Boolean(from.value) !== Boolean(to.value);
  }

  async function fetchAndSwap(url, container) {
    container.setAttribute('aria-busy', 'true');
    try {
      const response = await fetch(url, { headers: { 'X-Requested-With': 'XMLHttpRequest' } });
      if (window.handleUnauthenticatedAjax && window.handleUnauthenticatedAjax(response)) return;
      if (!response.ok) {
        // A 400 from a page that validates its own criteria (e.g. Migration Monitoring's
        // mandatory Entry Number) returns its exact message as a plain-text body - shown as-is
        // instead of the generic fallback, without touching the results/table already on screen.
        const serverMessage = response.status === 400 ? (await response.text()).trim() : '';
        if (window.showToast) window.showToast(serverMessage || 'Could not load results. Please try again.', 'error');
        return;
      }
      const html = await response.text();
      swapResults(container, html);
    } catch (e) {
      // Network failure (offline, DNS, server unreachable, etc.) - without this, the fetch
      // rejects silently, leaving whatever results were already on screen with no indication
      // the refresh/search/pagination click actually failed.
      if (window.showToast) window.showToast('Could not load results. Please check your connection and try again.', 'error');
    } finally {
      container.removeAttribute('aria-busy');
    }
  }

  function initListPage(form) {
    const targetId = form.getAttribute('data-list-page-form');
    const container = document.getElementById(targetId);
    if (!container) return;

    // The fetch/swap endpoint (data-list-page-form's action, or a pagination/page-size link's
    // href) returns a bare PartialView with no <head>/CSS/layout - it exists only to be
    // fetched via AJAX and swapped into the container. The address bar must therefore point at
    // the real full-page URL (data-list-page-page-url, i.e. the Index action) with the same
    // query string, not at that partial endpoint - otherwise a refresh, browser back/forward, or
    // a bookmarked/shared link loads the raw unstyled fragment as if it were the whole page.
    const pageUrl = form.getAttribute('data-list-page-page-url');

    // STEP 13 (2026-12-09 Dashboard review) - opt-in (data-list-page-sequence) request-ordering
    // guard, scoped to this one form/container pair. Every other list page leaves this attribute
    // unset and goes through the plain, unchanged fetchAndSwap below exactly as before - this only
    // changes behaviour where a page explicitly asks for it (currently Dashboard only, see
    // Index.cshtml). When enabled, only the MOST RECENTLY dispatched request from this form may
    // ever apply its response or clear aria-busy - an older one that resolves after a newer one
    // has already applied is discarded instead of overwriting it, and can never clear busy state
    // that actually belongs to the newer, still-in-flight request. This composes with Step 12's own
    // automatic-refresh guard in dashboard.js without any extra coordination: that guard already
    // treats aria-busy as "some user-driven request is still authoritative", which remains true for
    // exactly as long as the latest one hasn't resolved yet.
    const sequencingEnabled = form.hasAttribute('data-list-page-sequence');
    let latestRequestToken = 0;

    async function fetchAndSwapSequenced(url) {
      const myToken = ++latestRequestToken;
      container.setAttribute('aria-busy', 'true');
      try {
        const response = await fetch(url, { headers: { 'X-Requested-With': 'XMLHttpRequest' } });
        if (myToken !== latestRequestToken) return; // superseded by a newer request - discard
        if (window.handleUnauthenticatedAjax && window.handleUnauthenticatedAjax(response)) return;
        if (!response.ok) {
          const serverMessage = response.status === 400 ? (await response.text()).trim() : '';
          if (window.showToast) window.showToast(serverMessage || 'Could not load results. Please try again.', 'error');
          return;
        }
        const html = await response.text();
        if (myToken !== latestRequestToken) return; // superseded while the body was still loading
        swapResults(container, html);
        syncPageStateToUrl(container);
      } catch (e) {
        if (myToken !== latestRequestToken) return;
        if (window.showToast) window.showToast('Could not load results. Please check your connection and try again.', 'error');
      } finally {
        // Only the latest request may release busy state - an older one finishing last must not
        // clear it out from under a newer request that is still in flight.
        if (myToken === latestRequestToken) container.removeAttribute('aria-busy');
      }
    }

    function dispatch(url) {
      if (sequencingEnabled) {
        fetchAndSwapSequenced(url);
      } else {
        fetchAndSwap(url, container);
      }
    }

    function pushUrlState(fetchUrl, query) {
      if (!window.history || !window.history.pushState) return;
      const target = pageUrl ? (pageUrl + '?' + query) : fetchUrl;
      window.history.pushState({}, '', target);
    }

    // Opt-in generic "this field must be filled before searching" check (e.g. Migration
    // Monitoring's mandatory Entry Number) - a page enables it via data-list-page-required
    // naming the field, plus data-list-page-required-message for the exact text to show. Checked
    // client-side only, before the request is even sent - deliberately NOT re-enforced as a hard
    // error server-side (see that page's own controller): Clear must always be able to resolve to
    // the blank/initial state without tripping the same check, which a shared field-level rule
    // can't tell apart from a genuine blank Search click just by the request shape alone.
    function hasMissingRequiredField(form) {
      const fieldName = form.getAttribute('data-list-page-required');
      if (!fieldName) return false;
      const field = form.querySelector('[name="' + fieldName + '"]');
      return Boolean(field) && !field.value.trim();
    }

    // The actual fetch/swap/URL-push, with no validation - shared by a validated Search click and
    // an always-allowed Clear.
    function doSearch() {
      const query = new URLSearchParams(new FormData(form)).toString();
      const url = form.getAttribute('action') + '?' + query;
      dispatch(url);
      pushUrlState(url, query);
    }

    function submitForm() {
      if (hasMissingRequiredField(form)) {
        if (window.showToast) {
          window.showToast(form.getAttribute('data-list-page-required-message') || 'This field is required.', 'error');
        }
        return;
      }
      if (hasExactlyOneDate(form)) {
        if (window.showToast) {
          window.showToast('Please enter both From Date and To Date', 'error');
        }
        return;
      }
      doSearch();
    }

    form.addEventListener('submit', function (e) {
      e.preventDefault();
      submitForm();
    });

    const clearBtn = form.querySelector('[data-list-page-clear]');
    if (clearBtn) {
      clearBtn.addEventListener('click', function () {
        form.reset();
        // Bypasses submitForm()'s validation deliberately - see hasMissingRequiredField's comment.
        doSearch();
      });
    }

    container.addEventListener('click', function (e) {
      const link = e.target.closest('a[data-list-page-link]');
      if (!link || link.classList.contains('disabled')) return;
      e.preventDefault();
      const href = link.getAttribute('href');
      dispatch(href);
      const queryIndex = href.indexOf('?');
      pushUrlState(href, queryIndex >= 0 ? href.slice(queryIndex + 1) : '');
    });

    container.addEventListener('change', function (e) {
      const select = e.target.closest('[data-list-page-pagesize]');
      if (!select) return;
      const query = JSON.parse(select.getAttribute('data-query') || '{}');
      query.pageSize = select.value;
      query.pageNumber = 1;
      const queryString = new URLSearchParams(query).toString();
      const url = select.getAttribute('data-action') + '?' + queryString;
      dispatch(url);
      pushUrlState(url, queryString);
    });
  }

  document.addEventListener('DOMContentLoaded', function () {
    document.querySelectorAll('[data-list-page-form]').forEach(initListPage);
    // Covers the initial server-rendered results (before any AJAX swap has happened) - swapResults
    // above handles every subsequent search/pagination/page-size change.
    initTooltips(document);
  });

  // STEP 13 (2026-12-10 Dashboard review) - exposes syncPageStateToUrl so a page's own script
  // (dashboard.js) can reuse the exact same URL-correction logic for responses that don't go
  // through fetchAndSwapSequenced above - specifically the initial full page load and automatic
  // refresh ticks, neither of which is a list-page.js-driven request.
  window.DctListPage = { syncPageStateToUrl: syncPageStateToUrl };
})();
