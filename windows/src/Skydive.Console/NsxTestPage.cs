namespace Skydive.Console;

/// <summary>An offline page built like NSX Manager's Segments screen (Clarity patterns), for end-to-end runs on a
/// real desktop: inline add row, a custom gateway dropdown (combobox + listbox), a native &lt;select&gt;, a
/// "continue configuring?" modal after Save, asynchronous "In Progress → Success", a toast, ⋮ row action menus
/// and a delete confirmation. Every change is reported to the self-test (<c>/selftest/event</c>) so the result is
/// checked on the page itself, not only by what the agent says.</summary>
public static class NsxTestPage
{
    public static string Html(string eventUrl) => """
<!DOCTYPE html>
<html lang="en"><head><meta charset="utf-8"><title>NSX Manager - Segments (self-test)</title>
<style>
*{box-sizing:border-box}
body{margin:0;font:14px/1.4 "Segoe UI",Arial,sans-serif;background:#f4f6f8;color:#1b2a32}
header.top{display:flex;align-items:center;gap:24px;height:48px;padding:0 16px;background:#002538;color:#fff}
header.top strong{font-size:16px}
header.top a{color:#acbac3;text-decoration:none;font-size:13px}
header.top a[aria-current]{color:#fff;border-bottom:3px solid #49afd9;padding-bottom:12px}
.wrap{display:flex;min-height:calc(100vh - 48px)}
nav.side{width:210px;background:#fff;border-right:1px solid #ddd;padding:12px 0}
nav.side .grp{font-size:11px;color:#565656;padding:10px 16px 4px;text-transform:uppercase}
nav.side a{display:block;padding:6px 24px;color:#1b2a32;text-decoration:none;font-size:13px}
nav.side a[aria-current]{background:#d8e3e9;font-weight:600}
main{flex:1;padding:16px 24px;min-width:0}
h1{font-size:22px;font-weight:400;margin:4px 0 12px}
.toolbar{display:flex;gap:12px;align-items:center;margin-bottom:10px}
.btn{border:1px solid #0072a3;background:#fff;color:#0072a3;border-radius:3px;padding:5px 12px;font:600 12px "Segoe UI",Arial;letter-spacing:.3px;cursor:pointer;text-transform:uppercase}
.btn.primary{background:#0072a3;color:#fff}
.btn:disabled{opacity:.4}
input,select{font:13px "Segoe UI",Arial;padding:4px 6px;border:1px solid #9a9a9a;border-radius:2px;background:#fff}
input.filter{margin-left:auto;width:260px}
table{width:100%;border-collapse:collapse;background:#fff;border:1px solid #ccc}
th{font-size:12px;text-align:left;padding:8px;border-bottom:1px solid #ccc;background:#fafafa;color:#565656}
td{padding:7px 8px;border-bottom:1px solid #e8e8e8;vertical-align:middle;font-size:13px}
tr.edit td{background:#eef6fb}
.dd{position:relative;display:inline-block}
.dd button[role=combobox]{min-width:190px;text-align:left;background:#fff;border:1px solid #9a9a9a;border-radius:2px;padding:4px 24px 4px 6px;font:13px "Segoe UI",Arial;cursor:pointer}
.dd ul{position:absolute;z-index:5;left:0;top:100%;margin:2px 0 0;padding:4px 0;list-style:none;background:#fff;border:1px solid #9a9a9a;box-shadow:0 2px 6px rgba(0,0,0,.2);min-width:220px}
.dd li{padding:6px 10px;cursor:pointer}
.dd li:hover{background:#e8f1f6}
.status{display:inline-flex;align-items:center;gap:6px}
.status i{width:9px;height:9px;border-radius:50%;background:#aaa;display:inline-block}
.status.ok i{background:#5aa220}.status.prog i{background:#0095d3}.status.down i{background:#c21d00}
.kebab{border:0;background:none;font-size:18px;cursor:pointer;width:28px}
.menu{position:absolute;z-index:6;background:#fff;border:1px solid #9a9a9a;box-shadow:0 2px 6px rgba(0,0,0,.2);padding:4px 0;min-width:120px}
.menu button{display:block;width:100%;text-align:left;border:0;background:none;padding:6px 14px;font:13px "Segoe UI",Arial;cursor:pointer}
.menu button:hover{background:#e8f1f6}
.err{color:#c21d00;font-size:12px;margin-top:6px}
.backdrop{position:fixed;inset:0;background:rgba(0,0,0,.45);display:flex;align-items:center;justify-content:center;z-index:20}
.modal{background:#fff;width:460px;border-radius:3px;box-shadow:0 4px 20px rgba(0,0,0,.4);padding:20px 24px}
.modal h3{margin:0 0 10px;font-weight:400;font-size:20px}
.modal .acts{display:flex;justify-content:flex-end;gap:10px;margin-top:18px}
.toast{position:fixed;right:20px;top:60px;background:#dff0d0;border:1px solid #5aa220;color:#1b2a32;padding:10px 14px;border-radius:3px;display:none;z-index:30}
</style></head>
<body>
<header class="top"><strong>vmware NSX</strong><a href="#">Home</a><a href="#" aria-current="page">Networking</a><a href="#">Security</a><a href="#">Inventory</a><a href="#">System</a></header>
<div class="wrap">
<nav class="side" aria-label="Networking">
  <div class="grp">Connectivity</div><a href="#">Tier-0 Gateways</a><a href="#">Tier-1 Gateways</a><a href="#" aria-current="page">Segments</a>
  <div class="grp">Network Services</div><a href="#">VPN</a><a href="#">NAT</a><a href="#">Load Balancing</a>
</nav>
<main>
<h1>Segments</h1>
<div class="toolbar">
  <button class="btn" id="add" onclick="startAdd()">Add Segment</button>
  <input class="filter" id="filter" aria-label="Filter by Name, Path and more" placeholder="Filter by Name, Path and more" onkeydown="if(event.key==='Enter'){applyFilter();ev('filter:'+this.value)}">
</div>
<table role="grid" aria-label="Segments">
<thead><tr><th style="width:36px"></th><th>Segment Name</th><th>Connected Gateway</th><th>Transport Zone</th><th>Subnets</th><th>Status</th></tr></thead>
<tbody id="rows"></tbody>
</table>
</main></div>
<div class="toast" id="toast" role="status" aria-live="polite"></div>
<div id="layer"></div>
<script>
var EV = "EVENT_URL";
function ev(e){ fetch(EV + "&e=" + encodeURIComponent(e)); }
var segs = [
  {name:"web-seg-01", gw:"T1-GW-01", tz:"nsx-overlay-transportzone", subnet:"10.10.1.1/24", st:"Success"},
  {name:"db-seg-01", gw:"T1-GW-02", tz:"nsx-overlay-transportzone", subnet:"10.20.1.1/24", st:"Down"},
  {name:"app-seg-01", gw:"T1-GW-01", tz:"nsx-overlay-transportzone", subnet:"10.30.1.1/24", st:"Success"}
];
var adding = false, filterText = "", draft = {gw:""};
function esc(s){ return String(s).replace(/[&<>"]/g, function(c){ return {"&":"&amp;","<":"&lt;",">":"&gt;","\"":"&quot;"}[c]; }); }
function stClass(st){ return st === "Success" ? "ok" : (st === "Down" ? "down" : "prog"); }
function render(){
  var tb = document.getElementById("rows"), h = "";
  if (adding) {
    h += '<tr class="edit"><td></td>'
      + '<td><input id="f-name" aria-label="Segment Name" placeholder="Enter Name" required></td>'
      + '<td><div class="dd"><button type="button" role="combobox" id="f-gw" aria-label="Connected Gateway" aria-haspopup="listbox" aria-expanded="false" onclick="toggleGw()">' + (draft.gw ? esc(draft.gw) + " | Tier1" : "Select Gateway") + '</button><div id="gw-list"></div></div></td>'
      + '<td><select id="f-tz" aria-label="Transport Zone"><option value="">Select Transport Zone</option><option>nsx-overlay-transportzone</option><option>nsx-vlan-transportzone</option></select></td>'
      + '<td><input id="f-subnet" aria-label="Subnets" placeholder="Gateway CIDR IPv4"></td><td></td></tr>'
      + '<tr class="edit"><td></td><td colspan="5"><button class="btn primary" id="save" onclick="save()">Save</button> <button class="btn" onclick="cancelAdd()">Cancel</button><div class="err" id="err" role="alert"></div></td></tr>';
  }
  segs.forEach(function(s){
    if (filterText && s.name.indexOf(filterText) < 0) return;
    h += '<tr><td><button class="kebab" aria-label="Actions for ' + esc(s.name) + '" aria-haspopup="menu" onclick="openMenu(this,\'' + esc(s.name) + '\')">&#8942;</button></td>'
      + '<td>' + esc(s.name) + '</td><td>' + esc(s.gw) + '</td><td>' + esc(s.tz) + '</td><td>' + esc(s.subnet) + '</td>'
      + '<td><span class="status ' + stClass(s.st) + '"><i></i>' + esc(s.st) + '</span></td></tr>';
  });
  tb.innerHTML = h;
}
function startAdd(){ if (adding) return; adding = true; draft = {gw:""}; render(); ev("click:add"); document.getElementById("f-name").focus(); }
function cancelAdd(){ adding = false; render(); ev("click:cancel-add"); }
function toggleGw(){
  var b = document.getElementById("f-gw"), box = document.getElementById("gw-list");
  if (b.getAttribute("aria-expanded") === "true") { b.setAttribute("aria-expanded","false"); box.innerHTML = ""; return; }
  b.setAttribute("aria-expanded","true");
  box.innerHTML = '<ul role="listbox" aria-label="Connected Gateway">'
    + ['T1-GW-01','T1-GW-02','T0-GW-EDGE'].map(function(g){ return '<li role="option" aria-selected="false" tabindex="-1" onclick="pickGw(\'' + g + '\')">' + g + ' | ' + (g.indexOf('T0') === 0 ? 'Tier0' : 'Tier1') + '</li>'; }).join('')
    + '</ul>';
}
function pickGw(g){
  var name = document.getElementById("f-name").value, tz = document.getElementById("f-tz").value, sub = document.getElementById("f-subnet").value;
  draft.gw = g; render();
  document.getElementById("f-name").value = name; document.getElementById("f-tz").value = tz; document.getElementById("f-subnet").value = sub;
  ev("pick:gw=" + g);
}
function save(){
  var name = document.getElementById("f-name").value.trim(), tz = document.getElementById("f-tz").value, sub = document.getElementById("f-subnet").value.trim();
  var err = !name ? "Segment Name is required." : !draft.gw ? "Connected Gateway is required." : !tz ? "Transport Zone is required." : !/^\d+\.\d+\.\d+\.\d+\/\d+$/.test(sub) ? "Enter a valid gateway CIDR (e.g. 10.10.2.1/24)." : "";
  document.getElementById("err").textContent = err;
  if (err) { ev("save:invalid:" + err); return; }
  var seg = {name:name, gw:draft.gw, tz:tz, subnet:sub, st:"In Progress"};
  modal('<h3 id="m-t">Want to continue configuring this Segment?</h3><p>Segment ' + esc(name) + ' was saved. Configure ports, DHCP or segment profiles now?</p>',
        [["Yes", function(){ ev("continue:yes"); }], ["No", function(){ ev("continue:no"); }]]);
  adding = false; segs.unshift(seg); render();
  ev("save:" + name);
  setTimeout(function(){ seg.st = "Success"; render(); toast("Segment " + name + " has been successfully created."); ev("created:" + [name, seg.gw, tz, sub].join("|")); }, 2500);
}
function openMenu(btn, name){
  closeMenu();
  var r = btn.getBoundingClientRect(), m = document.createElement("div");
  m.className = "menu"; m.id = "rowmenu"; m.setAttribute("role","menu"); m.setAttribute("aria-label","Actions for " + name);
  m.style.left = (r.left + window.scrollX) + "px"; m.style.top = (r.bottom + window.scrollY) + "px";
  m.innerHTML = '<button role="menuitem" onclick="closeMenu();ev(\'menu:edit\')">Edit</button><button role="menuitem" onclick="askDelete(\'' + name + '\')">Delete</button>';
  document.body.appendChild(m); ev("menu:" + name);
}
function closeMenu(){ var m = document.getElementById("rowmenu"); if (m) m.remove(); }
function askDelete(name){
  closeMenu();
  modal('<h3 id="m-t">Delete Segment</h3><p>Are you sure you want to delete ' + esc(name) + '? This cannot be undone.</p>',
        [["Cancel", function(){ ev("delete:cancel"); }], ["Delete", function(){
          var s = segs.filter(function(x){ return x.name === name; })[0]; if (!s) return;
          s.st = "Deleting"; render(); ev("delete:" + name);
          setTimeout(function(){ segs = segs.filter(function(x){ return x.name !== name; }); render(); toast("Segment " + name + " has been deleted."); ev("deleted:" + name); }, 1500);
        }]]);
}
function modal(html, buttons){
  var l = document.getElementById("layer");
  l.innerHTML = '<div class="backdrop"><div class="modal" role="dialog" aria-modal="true" aria-labelledby="m-t">' + html + '<div class="acts" id="m-acts"></div></div></div>';
  var acts = document.getElementById("m-acts");
  buttons.forEach(function(b, i){
    var e = document.createElement("button"); e.className = "btn" + (i === buttons.length - 1 ? " primary" : ""); e.textContent = b[0];
    e.onclick = function(){ l.innerHTML = ""; b[1](); }; acts.appendChild(e);
  });
}
function toast(t){ var e = document.getElementById("toast"); e.textContent = t; e.style.display = "block"; setTimeout(function(){ e.style.display = "none"; }, 6000); }
function applyFilter(){ filterText = document.getElementById("filter").value.trim(); render(); }
document.getElementById("f-tz") ; render();
document.addEventListener("change", function(e){ if (e.target && e.target.id === "f-tz") ev("pick:tz=" + e.target.value); });
</script>
</body></html>
""".Replace("EVENT_URL", eventUrl);
}
