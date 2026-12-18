// Door scanner. Gets a 10-minute JWT from the cookie-authenticated /scan/token, then calls POST /api/checkin
// with "Authorization: Bearer". html5-qrcode (Apache-2.0) does the camera decoding.
(function () {
  var root = document.getElementById('scan-root');
  if (!root) return;
  var tokenUrl = root.getAttribute('data-token-url');
  var checkinUrl = root.getAttribute('data-checkin-url');
  var csrf = document.querySelector('#csrf-form input[name="__RequestVerificationToken"]').value;
  var resultBox = document.getElementById('scan-result');
  var counts = document.getElementById('scan-counts');
  var select = document.getElementById('event-select');
  var token = null, tokenExp = 0, scanner = null, lastCode = '', lastAt = 0;

  var MESSAGES = {
    OK: ['alert alert-success', 'OK: checked in'],
    ALREADY_USED: ['alert alert-warning', 'ALREADY USED'],
    WRONG_EVENT: ['alert alert-danger', 'WRONG EVENT'],
    REFUNDED: ['alert alert-danger', 'REFUNDED: do not admit'],
    INVALID: ['alert alert-danger', 'INVALID ticket'],
    EVENT_ENDED: ['alert alert-danger', 'EVENT ENDED'],
    NOT_STARTED: ['alert alert-warning', 'Check-in has not opened yet']
  };

  function show(cls, text) { resultBox.className = cls; resultBox.textContent = text; }

  function getToken() {
    if (token && Date.now() < tokenExp - 30000) return Promise.resolve(token);
    return fetch(tokenUrl, { method: 'POST', credentials: 'same-origin', headers: { 'RequestVerificationToken': csrf } })
      .then(function (r) { if (!r.ok) throw new Error('token ' + r.status); return r.json(); })
      .then(function (d) { token = d.token; tokenExp = Date.now() + d.expiresInSeconds * 1000; return token; });
  }

  function post(publicId, retried) {
    return getToken().then(function (t) {
      return fetch(checkinUrl, {
        method: 'POST',
        headers: { 'Authorization': 'Bearer ' + t, 'Content-Type': 'application/json' },
        body: JSON.stringify({ publicId: publicId, eventId: parseInt(select.value, 10) })
      });
    }).then(function (r) {
      if (r.status === 401 && !retried) { token = null; return post(publicId, true); }
      if (r.status === 429) { show('alert alert-warning', 'Too many scans, wait a moment.'); return null; }
      if (r.status === 401 || r.status === 403) { show('alert alert-danger', 'Not allowed (' + r.status + ').'); return null; }
      return r.json();
    });
  }

  function checkin(publicId) {
    publicId = (publicId || '').trim();
    if (!publicId) return;
    post(publicId, false).then(function (d) {
      if (!d) return;
      var m = MESSAGES[d.result] || ['alert alert-secondary', d.result];
      var who = d.firstName ? ' - ' + d.firstName + (d.ticketType ? ' (' + d.ticketType + ')' : '') : '';
      show(m[0], m[1] + who);
      counts.textContent = 'Checked in ' + d.checkedIn + ' of ' + d.total;
    }).catch(function () { show('alert alert-danger', 'Network or server error.'); });
  }

  document.getElementById('manual-submit').addEventListener('click', function () {
    var box = document.getElementById('manual-id'); checkin(box.value); box.value = '';
  });

  var startBtn = document.getElementById('camera-start'), stopBtn = document.getElementById('camera-stop');
  startBtn.addEventListener('click', function () {
    if (typeof Html5Qrcode === 'undefined') { show('alert alert-danger', 'Scanner library not loaded.'); return; }
    scanner = new Html5Qrcode('reader');
    scanner.start({ facingMode: 'environment' }, { fps: 10, qrbox: 250 }, function (text) {
      var now = Date.now();
      if (text === lastCode && now - lastAt < 3000) return; // the same QR is decoded many times per second
      lastCode = text; lastAt = now; checkin(text);
    }).then(function () { startBtn.disabled = true; stopBtn.disabled = false; })
      .catch(function (e) { show('alert alert-danger', 'Camera unavailable: ' + e); });
  });
  stopBtn.addEventListener('click', function () {
    if (!scanner) return;
    scanner.stop().then(function () { startBtn.disabled = false; stopBtn.disabled = true; });
  });
})();
