/* Wrapped: tile at the top of the Jellyfin home page. Added to index.html by TileInjector.cs; who sees it and its text come from /wrapped/api/tile. */
(function () {
  var ID = 'jfWrappedTile', HREF = document.currentScript.src.replace(/tile\.js.*$/, '');   // …/wrapped/, also below a base URL
  var css = '#' + ID + '{display:flex;align-items:center;gap:1em;margin:1em 3.3% .5em;padding:1em 1.3em;border-radius:.8em;'
    + 'text-decoration:none;color:#fff;background:linear-gradient(120deg,#a35cff 0%,#ff5c8a 100%);box-shadow:0 4px 14px rgba(0,0,0,.35)}'
    + '#' + ID + ':hover,#' + ID + ':focus{filter:brightness(1.1)}'
    + '#' + ID + ' .t{font-size:1.25em;font-weight:700;line-height:1.2}'
    + '#' + ID + ' .s{opacity:.9;font-size:.9em}'
    + '#' + ID + ' .a{margin-left:auto;font-size:1.8em;line-height:1}'
    + '@media (max-width:600px){#' + ID + '{margin:.8em 1em .4em;padding:.8em 1em}#' + ID + ' .t{font-size:1.05em}}';
  var st = document.createElement('style'); st.textContent = css; document.head.appendChild(st);
  var tiles = {};   // user id → title of the tile, null while loading, '' when the user does not get one (asked again on the next page change)
  function load(uid) {
    tiles[uid] = null;
    fetch(HREF + 'api/tile', { headers: { Authorization: 'MediaBrowser Token="' + window.ApiClient.accessToken() + '"' } })
      .then(function (r) { return r.ok ? r.json() : {}; }).then(function (t) { tiles[uid] = t.title || ''; ensure(); })
      .catch(function () { setTimeout(function () { delete tiles[uid]; ensure(); }, 30000); });   // server not reachable: try again
  }
  function ensure() {
    var tabs = document.querySelectorAll('#indexPage #homeTab');
    for (var i = 0; i < tabs.length; i++) {
      var tab = tabs[i];
      if (tab.querySelector('#' + ID)) continue;
      var uid = window.ApiClient && window.ApiClient.getCurrentUserId();
      if (!uid) continue;
      if (!(uid in tiles)) load(uid);
      if (!tiles[uid]) continue;
      var a = document.createElement('a');
      a.id = ID; a.href = HREF;
      a.innerHTML = '<div><div class="t"></div>'
        + '<div class="s">Dein Jahr in Filmen &amp; Serien</div></div><div class="a">&rsaquo;</div>';
      a.querySelector('.t').textContent = tiles[uid];
      a.addEventListener('click', function (e) {  // bypass the router of Jellyfin: real page change with history entry
        e.preventDefault(); e.stopPropagation(); window.location.assign(HREF);
      }, true);
      tab.insertBefore(a, tab.firstChild);
    }
  }
  var pending = false;
  new MutationObserver(function () {
    if (pending) return; pending = true;
    requestAnimationFrame(function () { pending = false; ensure(); });
  }).observe(document.documentElement, { childList: true, subtree: true });
  window.addEventListener('hashchange', function () {   // the first update or a changed setting shows up without reloading
    for (var uid in tiles) if (tiles[uid] === '') delete tiles[uid];
    ensure();
  });
})();
