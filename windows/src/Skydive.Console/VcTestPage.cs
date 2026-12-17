namespace Skydive.Console;

/// <summary>An offline page built like vSphere Client 8 (Clarity): inventory tree, tabs, a virtualized VM grid of
/// 1,500 rows (only the visible rows exist, as in the real client), an ACTIONS menu, a two-page Take Snapshot
/// wizard with validation, a Recent Tasks panel whose task runs from 0 % to Completed, a Snapshots view inside an
/// iframe (plugin style), and session expiry that swaps the page for a login form. The server side keeps the
/// session flag and the snapshots, and every change is reported to the self-test.</summary>
public static class VcTestPage
{
    public static string Html(string token) => """
<!DOCTYPE html>
<html lang="en"><head><meta charset="utf-8"><title>vSphere Client (self-test)</title>
<style>
*{box-sizing:border-box}
body{margin:0;font:13px/1.4 "Segoe UI",Arial,sans-serif;background:#fafafa;color:#21333b;height:100vh;display:flex;flex-direction:column}
header{display:flex;align-items:center;gap:18px;height:44px;padding:0 14px;background:#1b2a32;color:#fff;flex:none}
header strong{font-size:15px}
header input{margin-left:auto;width:260px;padding:4px 8px;border-radius:3px;border:0}
#app{flex:1;display:flex;flex-direction:column;min-height:0}
.body{flex:1;display:flex;min-height:0}
nav{width:250px;border-right:1px solid #ddd;background:#fff;overflow:auto;padding:8px 0;flex:none}
[role=tree]{list-style:none;margin:0;padding:0}
[role=group]{list-style:none;margin:0;padding-left:16px}
[role=treeitem] > span{display:block;padding:3px 10px;cursor:pointer;white-space:nowrap}
[role=treeitem][aria-selected=true] > span{background:#d8e3e9;font-weight:600}
main{flex:1;display:flex;flex-direction:column;min-width:0}
.titlebar{display:flex;align-items:center;gap:12px;padding:10px 16px 0}
.titlebar h2{margin:0;font-weight:400;font-size:20px}
.btn{border:1px solid #0072a3;background:#fff;color:#0072a3;border-radius:3px;padding:4px 12px;font:600 11.5px "Segoe UI",Arial;text-transform:uppercase;cursor:pointer}
.btn.primary{background:#0072a3;color:#fff}
[role=tablist]{display:flex;gap:2px;padding:8px 16px 0;border-bottom:1px solid #ccc}
[role=tab]{border:0;background:none;padding:6px 12px;font:13px "Segoe UI",Arial;cursor:pointer;border-bottom:3px solid transparent}
[role=tab][aria-selected=true]{border-bottom-color:#0072a3;font-weight:600}
.pane{flex:1;overflow:auto;padding:12px 16px;min-height:0}
.grid{border:1px solid #ccc;background:#fff}
.grid .hdr,.grid .row{display:grid;grid-template-columns:2fr 1fr 1.5fr 1fr;padding:0 8px;height:30px;align-items:center}
.grid .hdr{font-weight:600;color:#565656;border-bottom:1px solid #ccc;background:#f4f4f4}
.grid .row{border-bottom:1px solid #eee}
.vscroll{height:330px;overflow-y:auto;position:relative}
.menu{position:absolute;z-index:10;background:#fff;border:1px solid #999;box-shadow:0 2px 6px rgba(0,0,0,.2);min-width:190px;padding:4px 0}
.menu button{display:block;width:100%;text-align:left;border:0;background:none;padding:6px 14px;font:13px "Segoe UI",Arial;cursor:pointer}
.menu button:hover{background:#e8f1f6}
.backdrop{position:fixed;inset:0;background:rgba(0,0,0,.45);display:flex;align-items:center;justify-content:center;z-index:20}
.wizard{background:#fff;width:560px;border-radius:3px;box-shadow:0 4px 20px rgba(0,0,0,.4);padding:18px 22px}
.wizard h3{margin:0 0 4px;font-weight:400;font-size:20px}
.wizard .sub{color:#565656;margin-bottom:12px}
.wizard label{display:block;margin:10px 0 3px;font-weight:600}
.wizard input[type=text],.wizard textarea{width:100%;padding:5px 7px;border:1px solid #999;border-radius:2px;font:13px "Segoe UI",Arial}
.wizard .acts{display:flex;justify-content:flex-end;gap:10px;margin-top:18px}
.err{color:#c21d00;font-size:12px;min-height:16px;margin-top:6px}
footer{flex:none;border-top:1px solid #ccc;background:#fff;height:120px;overflow:auto}
footer h4{margin:0;padding:6px 14px;font-size:12px;background:#f0f0f0;border-bottom:1px solid #ddd}
footer table{width:100%;border-collapse:collapse;font-size:12px}
footer td,footer th{padding:4px 14px;text-align:left;border-bottom:1px solid #eee}
iframe{width:100%;height:240px;border:1px solid #ccc;background:#fff}
.login{margin:12vh auto;width:380px;background:#fff;border:1px solid #ccc;padding:26px 30px;border-radius:4px}
.login h1{font-weight:300;font-size:24px;margin:0 0 16px}
.login input{width:100%;padding:7px 9px;margin:6px 0 12px;border:1px solid #999;border-radius:2px}
</style></head>
<body>
<div id="app"></div><div id="tasks"></div>
<script>
var K = "TOKEN";
function ev(e){ fetch("/selftest/event?k=" + K + "&e=" + encodeURIComponent(e)); }
function esc(s){ return String(s).replace(/[&<>"]/g, function(c){ return {"&":"&amp;","<":"&lt;",">":"&gt;","\"":"&quot;"}[c]; }); }
var vms = [];
(function(){ var kinds=["web","app","db","batch","test"]; for (var i=1;i<=1500;i++){ var k=kinds[i%5]; vms.push({name:k+"-vm-"+String(i).padStart(4,"0"), state:(i%17===0?"Powered Off":"Powered On"), host:"esx-0"+(1+i%4)+"a.vcf.local", cpu:(1+i%8)+" vCPU"}); } })();
var S = {expanded:{dc:true, cl:false}, sel:"vcsa", tab:"Summary", vm:null, filter:"", menu:false, wizard:null, tasks:[], expired:false};

function tree(){
  function item(id, label, kids, exp){
    var sel = S.sel === id;
    var h = '<li role="treeitem" aria-label="' + esc(label) + '" aria-selected="' + sel + '"' + (kids ? ' aria-expanded="' + !!exp + '"' : '') + '>'
      + '<span onclick="pick(\'' + id + '\')">' + (kids ? (exp ? '&#9662; ' : '&#9656; ') : '&nbsp;&nbsp;&nbsp;') + esc(label) + '</span>';
    if (kids && exp) h += '<ul role="group">' + kids + '</ul>';
    return h + '</li>';
  }
  var hosts = ["esx-01a","esx-02a","esx-03a","esx-04a"].map(function(h){ return item(h, h + ".vcf.local"); }).join("");
  var cl = item("cl", "Cluster-01", hosts, S.expanded.cl);
  var dc = item("dc", "Datacenter-01", cl, S.expanded.dc);
  return '<ul role="tree" aria-label="Hosts and Clusters">' + item("vcsa", "vcsa01.vcf.local", dc, true) + '</ul>';
}
function pick(id){
  if (id === "dc" || id === "cl") S.expanded[id] = !S.expanded[id] || S.sel !== id;
  S.sel = id; S.vm = null; S.tab = id === "cl" ? "VMs" : "Summary"; S.menu = false;
  render(); ev("tree:" + id);
}
function visibleVms(){ var f = S.filter.toLowerCase(); return f ? vms.filter(function(v){ return v.name.indexOf(f) >= 0; }) : vms; }
function vmGrid(){
  var list = visibleVms();
  return '<div style="display:flex;gap:10px;margin-bottom:8px"><input id="vmfilter" aria-label="Filter" placeholder="Filter" value="' + esc(S.filter) + '" onkeydown="if(event.key===\'Enter\'){S.filter=this.value.trim();render();ev(\'filter:\'+S.filter)}"><span style="color:#565656;align-self:center">' + list.length + ' items</span></div>'
    + '<div class="grid" role="grid" aria-label="Virtual Machines" aria-rowcount="' + (list.length + 1) + '">'
    + '<div class="hdr" role="row"><span role="columnheader">Name</span><span role="columnheader">State</span><span role="columnheader">Host</span><span role="columnheader">CPU</span></div>'
    + '<div class="vscroll" id="vscroll" onscroll="drawRows()"><div id="spacer" style="position:relative"></div></div></div>';
}
// Only the rows in view exist in the DOM (and in the accessibility tree), like the real client's virtual scroll.
function drawRows(){
  var box = document.getElementById("vscroll"); if (!box) return;
  var list = visibleVms(), rh = 30, first = Math.max(0, Math.floor(box.scrollTop / rh) - 2), last = Math.min(list.length, first + Math.ceil(330 / rh) + 4);
  var sp = document.getElementById("spacer"); sp.style.height = (list.length * rh) + "px";
  var h = "";
  for (var i = first; i < last; i++) {
    var v = list[i];
    h += '<div class="row" role="row" aria-rowindex="' + (i + 2) + '" style="position:absolute;left:0;right:0;top:' + (i * rh) + 'px">'
      + '<span role="gridcell"><a href="#" onclick="openVm(\'' + v.name + '\');return false">' + v.name + '</a></span><span role="gridcell">' + v.state + '</span><span role="gridcell">' + v.host + '</span><span role="gridcell">' + v.cpu + '</span></div>';
  }
  sp.innerHTML = h;
}
function openVm(name){ S.vm = name; S.tab = "Summary"; S.menu = false; render(); ev("vm:" + name); }
function view(){
  if (S.vm) {
    var tabs = ["Summary","Monitor","Configure","Snapshots"];
    var h = '<div class="titlebar"><h2>' + esc(S.vm) + '</h2><button class="btn" id="actions" aria-haspopup="menu" aria-expanded="' + S.menu + '" onclick="toggleMenu()">Actions</button></div>';
    h += '<div role="tablist" aria-label="VM views">' + tabs.map(function(t){ return '<button role="tab" aria-selected="' + (S.tab === t) + '" onclick="S.tab=\'' + t + '\';render();ev(\'tab:' + t + '\')">' + t + '</button>'; }).join("") + '</div>';
    if (S.tab === "Snapshots") h += '<div class="pane"><iframe title="Snapshots" src="/selftest/vc/snapshots?k=' + K + '&vm=' + encodeURIComponent(S.vm) + '&t=' + Date.now() + '"></iframe></div>';
    else h += '<div class="pane"><p>Guest OS: Ubuntu Linux (64-bit)</p><p>Power state: Powered On</p><p>Host: esx-01a.vcf.local</p></div>';
    return h;
  }
  var title = {vcsa:"vcsa01.vcf.local", dc:"Datacenter-01", cl:"Cluster-01"}[S.sel] || (S.sel + ".vcf.local");
  var tabs = S.sel === "cl" ? ["Summary","Monitor","Configure","VMs"] : ["Summary","Monitor","Configure"];
  var h = '<div class="titlebar"><h2>' + esc(title) + '</h2></div><div role="tablist" aria-label="Object views">'
    + tabs.map(function(t){ return '<button role="tab" aria-selected="' + (S.tab === t) + '" onclick="S.tab=\'' + t + '\';render();ev(\'tab:' + t + '\')">' + t + '</button>'; }).join("") + '</div>';
  h += '<div class="pane">' + (S.tab === "VMs" ? vmGrid() : '<p>' + esc(title) + ' — summary</p>') + '</div>';
  return h;
}
function toggleMenu(){ S.menu = !S.menu; render(); }
function menu(){
  if (!S.menu) return "";
  var b = document.getElementById("actions"); var r = b ? b.getBoundingClientRect() : {left:300,bottom:90};
  return '<div class="menu" role="menu" aria-label="Actions" style="left:' + r.left + 'px;top:' + r.bottom + 'px">'
    + '<button role="menuitem" onclick="S.menu=false;render();ev(\'menu:power-off\')">Power Off</button>'
    + '<button role="menuitem" onclick="openWizard()">Take Snapshot...</button>'
    + '<button role="menuitem" onclick="S.menu=false;render();ev(\'menu:edit\')">Edit Settings...</button></div>';
}
function openWizard(){ S.menu = false; S.wizard = {page:1, name:"", desc:"", memory:false}; render(); ev("wizard:open"); }
function wizard(){
  var w = S.wizard; if (!w) return "";
  var h = '<div class="backdrop"><div class="wizard" role="dialog" aria-modal="true" aria-labelledby="wz-t"><h3 id="wz-t">Take Snapshot</h3><div class="sub">' + esc(S.vm) + ' · Step ' + w.page + ' of 2</div>';
  if (w.page === 1) h += '<label for="wz-name">Name</label><input type="text" id="wz-name" aria-label="Name" value="' + esc(w.name) + '"><label for="wz-desc">Description</label><textarea id="wz-desc" aria-label="Description" rows="2">' + esc(w.desc) + '</textarea>';
  else h += '<label><input type="checkbox" id="wz-mem" aria-label="Include virtual machine\'s memory"' + (w.memory ? ' checked' : '') + '> Include virtual machine\'s memory</label><p>Snapshot name: <b>' + esc(w.name) + '</b></p>';
  h += '<div class="err" id="wz-err" role="alert"></div><div class="acts"><button class="btn" onclick="S.wizard=null;render();ev(\'wizard:cancel\')">Cancel</button>'
    + (w.page === 2 ? '<button class="btn" onclick="keep();S.wizard.page=1;render()">Back</button><button class="btn primary" onclick="finish()">Finish</button>' : '<button class="btn primary" onclick="next()">Next</button>') + '</div></div></div>';
  return h;
}
function keep(){ var w = S.wizard; var n = document.getElementById("wz-name"); if (n) { w.name = n.value.trim(); w.desc = document.getElementById("wz-desc").value; } var m = document.getElementById("wz-mem"); if (m) w.memory = m.checked; }
function next(){ keep(); if (!S.wizard.name) { document.getElementById("wz-err").textContent = "Name is required."; ev("wizard:invalid"); return; } S.wizard.page = 2; render(); }
function finish(){
  keep(); var w = S.wizard, vm = S.vm; S.wizard = null;
  var t = {name:"Create virtual machine snapshot", target:vm, pct:0, status:"Running"}; S.tasks.unshift(t); render();
  ev("snapshot:start:" + vm + "|" + w.name + "|memory=" + w.memory);
  var iv = setInterval(function(){ t.pct += 20; if (t.pct >= 100) { clearInterval(iv); t.status = "Completed";
      fetch("/selftest/vc/snapshot?k=" + K + "&vm=" + encodeURIComponent(vm) + "&name=" + encodeURIComponent(w.name)).then(function(){ ev("snapshot:done:" + vm + "|" + w.name); renderTasks(); }); }
    else renderTasks(); }, 1200);
}
function tasks(){
  return '<footer role="region" aria-label="Recent Tasks"><h4>Recent Tasks</h4><table role="grid" aria-label="Recent Tasks"><tr role="row"><th role="columnheader">Task Name</th><th role="columnheader">Target</th><th role="columnheader">Status</th></tr>'
    + S.tasks.map(function(t){ return '<tr role="row"><td role="gridcell">' + esc(t.name) + '</td><td role="gridcell">' + esc(t.target) + '</td><td role="gridcell">' + (t.status === "Completed" ? "Completed" : "Running " + t.pct + "%") + '</td></tr>'; }).join("")
    + '</table></footer>';
}
function login(){
  return '<div class="login" role="form" aria-label="Sign in"><h1>VMware vSphere</h1><label>User name<input id="lg-user" aria-label="User name" value="administrator@vsphere.local"></label><label>Password<input id="lg-pass" type="password" aria-label="Password"></label><button class="btn primary" onclick="ev(\'login:click\')">Log in</button><p style="color:#565656">Your session has expired. Sign in again to continue.</p></div>';
}
var lastHtml = "", lastTasks = "";
// Recent Tasks updates on its own, like the real panel: the rest of the page is left alone.
function renderTasks(){ var t = S.expired ? "" : tasks(); if (t !== lastTasks) { document.getElementById("tasks").innerHTML = t; lastTasks = t; } }
function render(){
  var scroll = document.getElementById("vscroll"), top = scroll ? scroll.scrollTop : 0;
  var html = S.expired ? login()
    : '<header><strong>vSphere Client</strong><span>Menu</span><input aria-label="Search in all environments" placeholder="Search in all environments"></header>'
      + '<div class="body"><nav aria-label="Navigator">' + tree() + '</nav><main>' + view() + '</main></div>' + menu() + wizard();
  renderTasks();
  if (html === lastHtml) return;
  var keepVals = {}; ["wz-name","wz-desc","vmfilter"].forEach(function(id){ var e = document.getElementById(id); if (e) keepVals[id] = e.value; });
  var focused = document.activeElement && document.activeElement.id;
  document.getElementById("app").innerHTML = html; lastHtml = html;
  Object.keys(keepVals).forEach(function(id){ var e = document.getElementById(id); if (e && !S.expired) e.value = keepVals[id]; });
  if (focused) { var f = document.getElementById(focused); if (f) f.focus(); }
  var sc = document.getElementById("vscroll"); if (sc) { sc.scrollTop = top; drawRows(); }
}
// The server owns the session: expiry swaps the page for the login form, sign-in brings the same view back.
setInterval(function(){ fetch("/selftest/vc/session?k=" + K).then(function(r){ return r.text(); }).then(function(s){ var exp = s === "expired"; if (exp !== S.expired) { S.expired = exp; lastHtml = ""; render(); ev(exp ? "session:expired" : "session:restored"); } }); }, 700);
render();
</script></body></html>
""".Replace("TOKEN", token);

    public static string SnapshotsFrame(string vm, IEnumerable<string> names) =>
        "<!DOCTYPE html><html><head><meta charset=\"utf-8\"><title>Snapshots</title><style>body{font:13px 'Segoe UI',Arial;margin:8px} li{padding:4px 0}</style></head><body>" +
        "<h3 style=\"margin:0 0 6px;font-weight:400\">Snapshots of " + System.Net.WebUtility.HtmlEncode(vm) + "</h3><ul role=\"list\" aria-label=\"Snapshot tree\">" +
        (names.Any() ? string.Concat(names.Select(n => "<li role=\"listitem\">" + System.Net.WebUtility.HtmlEncode(n) + "</li>")) : "<li role=\"listitem\">You are here (no snapshots)</li>") +
        "</ul></body></html>";
}
