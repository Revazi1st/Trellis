/* The reconnect dialog's half in the browser (docs/design-system.md, Reconnect dialog). When a circuit's
   connection drops, blazor.web.js finds the dialog by its id, sets the state as a class on it, writes the
   seconds to the next attempt into it and dispatches components-reconnect-state-changed on it (the event is
   .NET 10's). It does not open the dialog and it does not reload the page: this file does both. A file,
   never an inline script, and nothing here writes a style: the host's Content-Security-Policy allows
   scripts and styles from the host's own files only. A module: it runs once, after the document is parsed,
   so the dialog is there. */
const dialog = document.getElementById("components-reconnect-modal");
const retryButton = document.getElementById("components-reconnect-button");
// The button's word as the markup wrote it: put back after an attempt, so the markup stays its one home.
const retryLabel = retryButton.textContent;

// True from the moment the connection is reported down until it is back: while it is, the dialog stays open.
let down = false;

// The event does not bubble: the listener sits on the dialog itself.
dialog.addEventListener("components-reconnect-state-changed", (event) => {
  switch (event.detail.state) {
    case "show":
      down = true;
      dialog.setAttribute("aria-describedby", "reconnect-status");
      if (!dialog.open) dialog.showModal();
      break;
    case "hide":
      down = false;
      document.removeEventListener("visibilitychange", retryWhenVisible);
      dialog.close();
      break;
    case "failed":
    case "paused":
    case "resume-failed":
      // A reconnect loop the framework has already let go of can still report failed after hide.
      if (!down) break;
      // The first line is hidden now, and a hidden line named by aria-describedby still describes the dialog.
      dialog.setAttribute("aria-describedby", "reconnect-failed");
      // The automatic attempts are over (or, from .NET 11, the server paused the circuit): Retry is showing.
      retryButton.focus();
      document.addEventListener("visibilitychange", retryWhenVisible);
      break;
    case "rejected":
      // The server answered and has neither the circuit nor what it kept of it: only a fresh page goes on.
      location.reload();
      break;
  }
});

// Escape must not leave a dead page behind a closed dialog. The closedby attribute stops it where the
// browser knows it; elsewhere the dialog closes and is opened again here.
dialog.addEventListener("close", () => {
  if (down && !dialog.open) dialog.showModal();
});

retryButton.addEventListener("click", retry);

// blazor.web.js does not guard reconnect(), and a second attempt that fails after the first connected stops the first one's connection.
let retrying = false;

async function retry() {
  if (retrying) return;
  retrying = true;
  retryButton.textContent = "Retrying…";
  document.removeEventListener("visibilitychange", retryWhenVisible);
  try {
    // true: the circuit is back, and the framework reports "hide". false: the server answered and no longer
    // holds the circuit. A throw: the server did not answer.
    if (await Blazor.reconnect()) return;
    // A new circuit for this page, from what the server kept of the old one. It takes the session from
    // the browser's cookie again, so the user stays signed in unless the session ended meanwhile.
    if (await Blazor.resumeCircuit()) {
      down = false;
      dialog.close();
      return;
    }
    location.reload();
  } catch {
    document.addEventListener("visibilitychange", retryWhenVisible);
  } finally {
    retrying = false;
    retryButton.textContent = retryLabel;
  }
}

function retryWhenVisible() {
  if (document.visibilityState === "visible") retry();
}
