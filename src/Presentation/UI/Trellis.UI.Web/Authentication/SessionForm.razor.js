/* The last step of a sign-in in a browser (Authentication/SessionForm.razor): the session host parked the
   token pair on the server under a one-time ticket, and this posts the ticket with the page's own
   antiforgery token to /session/start, which writes the session cookie and sends the browser on. The
   tokens never come here. A file, never an inline script: the host's Content-Security-Policy allows
   scripts from its own files only, and form targets on its own origin only. */
export function start(ticket, returnUrl) {
  const form = document.getElementById("session-start");
  form.elements.namedItem("ticket").value = ticket;
  form.elements.namedItem("returnUrl").value = returnUrl;
  form.submit();
}
