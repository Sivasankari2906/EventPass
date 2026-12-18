// Progressive enhancement: the form works without this file. Shows a live total from the JSON quote endpoint.
(function () {
  var form = document.getElementById('checkout-form');
  if (!form || !window.fetch) return;
  var url = form.getAttribute('data-quote-url');
  var total = document.getElementById('live-total');
  var errBox = document.getElementById('checkout-errors');
  var inputs = document.querySelectorAll('input.qty-input');
  var seq = 0, timer = null;

  function refresh() {
    var params = new URLSearchParams();
    inputs.forEach(function (i) { if (i.value !== '') params.append('qty[' + i.getAttribute('data-type-id') + ']', i.value); });
    var mine = ++seq;
    fetch(url + '?' + params.toString(), { headers: { 'Accept': 'application/json' }, credentials: 'same-origin' })
      .then(function (r) { return r.json(); })
      .then(function (d) {
        if (mine !== seq) return; // a newer request is in flight
        total.textContent = d.total;
        errBox.textContent = '';
        d.errors.forEach(function (m) { var div = document.createElement('div'); div.textContent = m; errBox.appendChild(div); });
      })
      .catch(function () { /* keep the server-rendered state; the form still works */ });
  }
  inputs.forEach(function (i) {
    i.addEventListener('input', function () { clearTimeout(timer); timer = setTimeout(refresh, 150); });
  });
  refresh();
})();
