namespace ArchiveLossless;

internal static class HomePage
{
    public const string Html = """
<!doctype html><html lang="zh-CN"><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>公开现场 FLAC 下载</title><style>body{font:16px system-ui;max-width:840px;margin:40px auto;padding:0 20px;background:#faf8f2;color:#24231f}h1{font-size:28px}button,input{font:inherit;padding:9px;border:1px solid #ccc;border-radius:6px}button{cursor:pointer;background:#fff}li{margin:16px 0}#status{white-space:pre-wrap;padding:16px;background:white}small{color:#666}a{color:#a33629}</style>
<h1>公开现场 FLAC 下载</h1><p>Internet Archive 艺人授权现场录音。搜索演出，再选择 FLAC 曲目。此服务不提供主流录音室曲库。</p>
<form id="search"><input id="query" placeholder="艺人名，如 Mogwai" required maxlength="150"><button>搜索演出</button></form>
<ol id="results"></ol><div id="status" role="status">文件经过 MD5、FLAC 编码与完整解码检查后才可下载。FLAC 不保证上游从未有损转码。</div>
<script>
const list=document.querySelector('#results'),status=document.querySelector('#status');
function node(tag,text){const n=document.createElement(tag);n.textContent=text;return n;}
async function json(url,options){const r=await fetch(url,options);const j=await r.json();if(!r.ok)throw Error(j.title||'请求失败');return j;}
document.querySelector('#search').onsubmit=async e=>{e.preventDefault();list.replaceChildren();status.textContent='搜索演出…';try{const rows=await json('/search?query='+encodeURIComponent(document.querySelector('#query').value));for(const row of rows){const li=node('li','');const b=node('button',row.title+' · '+row.creator);b.onclick=()=>show(row.identifier);li.append(b);list.append(li);}status.textContent=rows.length?'选择演出以查看原始 FLAC。':'没有找到演出。';}catch(e){status.textContent=e.message;}};
async function show(id){status.textContent='读取曲目…';try{const item=await json('/items/'+encodeURIComponent(id));list.replaceChildren();for(const f of item.files){const li=node('li','');const b=node('button',(f.title||f.fileName)+' · '+(f.bytes/1048576).toFixed(1)+' MiB');b.onclick=async()=>{b.disabled=true;status.textContent='完整下载并校验中，请保持页面打开…';try{const r=await json('/downloads',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({identifier:id,fileName:f.fileName})});status.replaceChildren(node('p',r.codec+' · '+r.sampleRate+' Hz · '+r.bitsPerSample+' bit · '+r.durationSeconds.toFixed(1)+' 秒'));const a=node('a','保存 '+r.fileName);a.href=r.fileUrl;a.download=r.fileName;status.append(a);}catch(e){status.textContent=e.message;}finally{b.disabled=false;}};li.append(b);list.append(li);}status.textContent=item.files.length?'选择一首曲目，下载并校验。':'没有符合条件的原始 FLAC 文件。';}catch(e){status.textContent=e.message;}}
</script></html>
""";
}
