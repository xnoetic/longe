using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Longe.Agent;
using Longe.Core;
using Longe.LocalStorage;
using Longe.PluginArtifacts;

namespace Longe.Host;

// R-111, D-140. Mechanically assemble a self-contained offline Longe bundle from a validated
// kept desk surface and the pinned MIT Baici renderer. Zero model code generation.
internal static class SurfaceAppPacker
{
    internal sealed record BuiltSurfaceApp(
        LocalContentSnapshot Snapshot, string PackageId, string Name, string[] RemovedButtons);

    private static readonly Lazy<string> Renderer = new(() =>
    {
        using var stream = typeof(SurfaceAppPacker).Assembly.GetManifestResourceStream("Longe.BaiciRenderer")
            ?? throw new InvalidOperationException("Missing embedded Baici renderer.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    });

    // The page bridge refuses longer text. An application that could never save must not be offered.
    internal const int MaxSavedText = 24000;

    internal static string PackageIdFor(string keptId) =>
        keptId is { Length: >= 16 } && keptId.All(char.IsAsciiHexDigitLower)
            ? "local.surface." + keptId[..16]
            : throw new HostError("BAD_INPUT", 400);

    internal static string AppNameFor(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "我的界面";
        var sb = new StringBuilder(48);
        foreach (var rune in raw.Trim().EnumerateRunes())
        {
            var cat = Rune.GetUnicodeCategory(rune);
            if (cat is UnicodeCategory.Control or UnicodeCategory.Format) continue;
            if (sb.Length + rune.Utf16SequenceLength > 48) break;
            sb.Append(rune);
        }
        var cleaned = sb.ToString().Trim();
        return cleaned.Length > 0 ? cleaned : "我的界面";
    }

    internal static BuiltSurfaceApp Build(KeptSurface item, string? customTitle, string? stateOverride)
    {
        var ui = stateOverride != null
            ? GeneratedUiValidator.CopyWithValues(item.Ui, stateOverride)
            : item.Ui;
        if (!GeneratedUiValidator.HasEditableControls(ui))
            throw new HostError("BAD_INPUT", 400);
        var (strippedUi, removedButtons) = GeneratedUiValidator.StripConversationButtons(ui);
        var packageId = PackageIdFor(item.Id);
        var name = AppNameFor(customTitle ?? item.Title);

        using var doc = JsonDocument.Parse(strippedUi);
        var surface = doc.RootElement.GetProperty("createSurface");
        if (surface.TryGetProperty("dataModel", out var model) && model.GetRawText().Length > MaxSavedText)
            throw new HostError("CAPTURE_TOO_LARGE", 400);
        var surfaceJson = surface.GetRawText();
        var safeSurfaceJson = surfaceJson
            .Replace("<", "\\u003c", StringComparison.Ordinal)
            .Replace("\u2028", "\\u2028", StringComparison.Ordinal)
            .Replace("\u2029", "\\u2029", StringComparison.Ordinal);

        var manifest = BuildManifest(packageId, name);
        var html = BuildHtml(name, safeSurfaceJson, Renderer.Value);
        var snapshot = LocalContentSnapshot.FromFiles(new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            [PluginArtifactArchive.ManifestPath] = Encoding.UTF8.GetBytes(manifest),
            ["index.html"] = Encoding.UTF8.GetBytes(html)
        });
        return new BuiltSurfaceApp(snapshot, packageId, name, removedButtons);
    }

    private static string BuildManifest(string packageId, string name)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new() { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartObject();
            writer.WriteString("packageId", packageId);
            writer.WriteString("name", name);
            writer.WriteString("version", "1.0.0");
            writer.WriteString("kind", "bundle");
            writer.WriteString("entry", "index.html");
            writer.WriteString("contract", ">=1.0.0 <2.0.0");
            writer.WriteStartArray("capabilities");
            writer.WriteStringValue("data.read");
            writer.WriteStringValue("data.write");
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static string BuildHtml(string name, string safeSurfaceJson, string renderer)
    {
        var title = WebUtility.HtmlEncode(name);
        return $$"""
<!doctype html>
<html lang="zh-CN" data-style="qingliu">
<head>
<meta charset="utf-8">
<title>{{title}}</title>
<style>
:root{color-scheme:light;--bg:light-dark(oklch(.98 .004 85),oklch(.165 .011 240));--well:light-dark(oklch(.946 .006 85),oklch(.178 .012 240));--card:light-dark(oklch(1 0 0),oklch(.215 .013 240));--line:light-dark(oklch(.896 .008 85),oklch(.3 .014 240));--ink:light-dark(oklch(.21 .01 85),oklch(.935 .007 240));--soft:light-dark(oklch(.46 .01 85),oklch(.77 .012 240));--warn:light-dark(oklch(.47 .16 26),oklch(.75 .125 26))}
:root[data-style=baici]{--bg:light-dark(oklch(.936 .0085 226),oklch(.17 .017 243));--well:light-dark(oklch(.9 .0115 226),oklch(.15 .017 243));--card:light-dark(oklch(.995 .0015 226),oklch(.276 .026 243));--line:light-dark(oklch(.3 .03 232/.16),oklch(1 0 0/.12));--ink:light-dark(oklch(.232 .019 232),oklch(.94 .007 235));--soft:light-dark(oklch(.452 .019 232),oklch(.768 .015 235));--warn:light-dark(oklch(.47 .16 26),oklch(.755 .125 28))}
*{box-sizing:border-box}
body{margin:0;min-height:100dvh;background:var(--bg);color:var(--ink);padding:16px 22px 28px;font:14px/1.55 -apple-system,BlinkMacSystemFont,"Segoe UI","PingFang SC","Microsoft YaHei",system-ui,sans-serif}
.bar{max-width:720px;margin:0 auto 12px;display:flex;align-items:center;justify-content:flex-end}
.sw{display:inline-flex;align-items:center;gap:2px;padding:3px;border-radius:10px;background:var(--well);box-shadow:inset 0 0 0 1px var(--line)}
:root[data-style=baici] .sw{border-radius:99px}
.sw button{appearance:none;border:0;background:none;color:var(--soft);font:inherit;font-size:12px;font-weight:500;line-height:1.35;min-height:26px;padding:0 10px;border-radius:7px;cursor:pointer}
:root[data-style=baici] .sw button{border-radius:99px}
.sw button:hover{color:var(--ink)}
.sw button[aria-checked=true]{background:var(--card);color:var(--ink);font-weight:600;box-shadow:inset 0 0 0 1px var(--line),0 1px 2px rgb(0 0 0/.06)}
.sw button:focus-visible{outline:2px solid var(--warn);outline-offset:2px}
main{max-width:720px;margin:0 auto}
#s{max-width:720px;margin:12px auto 0;padding:0 4px;min-height:20px;font-size:12px;color:var(--soft)}
#s.err{color:var(--warn)}
</style>
</head>
<body>
<div class="bar"><div class="sw" id="uiStyleSwitch" role="radiogroup" aria-label="界面风格"><button type="button" role="radio" data-ui-style="qingliu" aria-checked="true">清琉</button><button type="button" role="radio" data-ui-style="baici" aria-checked="false" tabindex="-1">白瓷</button></div></div>
<main id="v"></main>
<p id="s" role="status"></p>
<script type="application/json" id="d">{{safeSurfaceJson}}</script>
<script>
{{renderer}}
</script>
<script>
(async()=>{
const L=window.Longe,say=document.getElementById('s'),host=document.getElementById('v');
const spec=JSON.parse(document.getElementById('d').textContent);
const setTheme=t=>{const dark=t==='dark';document.documentElement.dataset.theme=dark?'dark':'light';document.documentElement.style.colorScheme=dark?'dark':'light'};
setTheme(L.theme);
const tree=host.attachShadow({mode:'open'});
const style=document.createElement('style');
style.textContent=baiciRenderer.style;
const panel=document.createElement('div');
panel.className='slab';
tree.append(style,panel);
const styleBox=document.getElementById('uiStyleSwitch');
const styleBtns=[...styleBox.querySelectorAll('[data-ui-style]')];
const styleOrder=['qingliu','baici'];
const styleLost='界面风格没有存上，已换回原来的风格。';
let curStyle='qingliu';
const applyStyle=s=>{
  const next=s==='baici'?'baici':'qingliu';
  curStyle=next;
  document.documentElement.dataset.style=next;
  if(next==='baici')panel.dataset.style='baici';
  else delete panel.dataset.style;
  for(const b of styleBtns){const on=b.dataset.uiStyle===next;b.setAttribute('aria-checked',String(on));b.tabIndex=on?0:-1;}
};
const pickStyle=async s=>{
  const next=s==='baici'?'baici':'qingliu';
  applyStyle(next);
  if(typeof L.setUiStyle==='function'&&!L.checking){
    try{await L.setUiStyle(next);if(say.textContent===styleLost)tell('')}catch{tell(styleLost,true)}
  }
};
applyStyle(L.uiStyle||document.documentElement.dataset.style);
for(const b of styleBtns){b.addEventListener('click',()=>pickStyle(b.dataset.uiStyle));}
styleBox.addEventListener('keydown',e=>{
  const i=styleOrder.indexOf(curStyle),n=styleOrder.length;
  const to={ArrowRight:(i+1)%n,ArrowDown:(i+1)%n,ArrowLeft:(i+n-1)%n,ArrowUp:(i+n-1)%n,Home:0,End:n-1}[e.key];
  if(to==null)return;
  e.preventDefault();
  void pickStyle(styleOrder[to]);
  styleBtns[to]?.focus();
});
addEventListener('longe:workspace',e=>{
  if(e.detail?.preferences?.theme)setTheme(e.detail.preferences.theme);
  if(e.detail?.preferences?.uiStyle)applyStyle(e.detail.preferences.uiStyle);
});
const tell=(text,err=false)=>{say.textContent=text;say.classList.toggle('err',err)};
const initial=spec.dataModel;
let rev=0,timer=null,busy=false,again=false,last=null,frozen=false;
try{
  const saved=await L.read();
  rev=saved.revision||0;
  if(saved.text){
    const parsed=JSON.parse(saved.text);
    if(parsed&&typeof parsed==='object'&&!Array.isArray(parsed))spec.dataModel=parsed;
  }
}catch{tell('未能读取上次保存的内容，已按初始值打开。',true)}
const save=async()=>{
  clearTimeout(timer);timer=null;
  if(L.checking||frozen||last===null)return;
  if(busy){again=true;return}
  busy=true;
  const payload=JSON.stringify(last);
  if(payload.length>{{MaxSavedText}}){tell('内容超过单应用保存上限，请精简后再试。',true);busy=false;return}
  try{
    const res=await L.save(payload,rev);
    rev=res.revision;
    if(!again&&timer===null)tell('已保存');
  }catch(err){
    const msg=err?.message==='DRAFT_CONFLICT'||err?.message==='STALE'
      ?'内容刚在别处改过，请重新打开。'
      :'没能保存，请重新打开后再试。';
    tell(msg,true);
  }finally{
    busy=false;
    if(again){again=false;save()}
  }
};
const mount=()=>baiciRenderer.mount(panel,spec,{
  onChange:next=>{
    last=next;
    if(L.checking||frozen)return;
    tell('正在保存…');clearTimeout(timer);timer=setTimeout(save,300);
  }
});
try{mount()}catch(error){
  if(spec.dataModel===initial)throw error;
  // Keep what was saved: show the original values and write nothing over it.
  frozen=true;spec.dataModel=initial;panel.replaceChildren();mount();
  tell('上次保存的内容暂时无法显示，已按初始值打开，改动不会保存。',true);
}
// The delay only thins out a drag. Finishing an edit or leaving the page writes at once.
const flush=()=>{if(timer!==null)save()};
tree.addEventListener('change',flush);
addEventListener('blur',flush);
addEventListener('pagehide',flush);
document.addEventListener('visibilitychange',()=>{if(document.visibilityState==='hidden')flush()});
L.ready();
})();
</script>
</body>
</html>
""";
    }
}
