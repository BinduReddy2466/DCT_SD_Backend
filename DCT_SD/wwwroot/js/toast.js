// window.showToast(message, variant) - variant: 'success' | 'warning' | 'error' | 'default'.
// 'default' is this app's validation-style nudge (e.g. Fetching Management's "At least one
// search criterion is required.", Manual Validation's "Entry Number is required.") - every
// existing caller across the app already passes one of these four, so none needed updating.
//
// Auto-dismiss duration is type-based (client requirement, 2026-11-30 - previously a flat
// 3600ms for every variant): long enough to read, short enough that a stale message never
// lingers past the next action. Each call creates its own independent toastEl + bootstrap.Toast
// instance (unchanged) - several toasts showing at once already dismiss on their own separate
// timers, never on a shared one, so this alone also satisfies "handle multiple messages'
// dismissal independently."
var TOAST_DURATIONS_MS = {
  success: 3000,
  warning: 4000,
  error: 5000,
  default: 4000, // validation-style messages
};

window.showToast = function (message, variant) {
  var container = document.getElementById('toastContainer');
  if (!container) return;

  var isWarning = variant === 'warning';
  var bg = variant === 'success' ? 'bg-success' : variant === 'error' ? 'bg-danger' : isWarning ? 'bg-warning' : 'bg-dark';
  var textClass = isWarning ? 'text-dark' : 'text-white';
  var closeClass = isWarning ? 'btn-close me-2 m-auto' : 'btn-close btn-close-white me-2 m-auto';

  var toastEl = document.createElement('div');
  toastEl.className = 'toast align-items-center ' + textClass + ' ' + bg + ' border-0 mb-2';
  toastEl.setAttribute('role', 'alert');
  toastEl.innerHTML =
    '<div class="d-flex"><div class="toast-body"></div>' +
    '<button type="button" class="' + closeClass + '" data-bs-dismiss="toast" aria-label="Close"></button></div>';
  toastEl.querySelector('.toast-body').textContent = message;
  container.appendChild(toastEl);

  var delay = TOAST_DURATIONS_MS[variant] || TOAST_DURATIONS_MS.default;
  var bsToast = new bootstrap.Toast(toastEl, { delay: delay });
  bsToast.show();
  toastEl.addEventListener('hidden.bs.toast', function () {
    toastEl.remove();
  });
};

// Counterpart to modal-loader.js stashing a toast in sessionStorage before a client-side
// location.reload() - the reload lands here, so this is what actually shows it.
document.addEventListener('DOMContentLoaded', function () {
  var pending = sessionStorage.getItem('pendingToast');
  if (!pending) return;
  sessionStorage.removeItem('pendingToast');
  try {
    var toast = JSON.parse(pending);
    window.showToast(toast.message, toast.variant);
  } catch (e) { /* malformed value, nothing to show */ }
});
