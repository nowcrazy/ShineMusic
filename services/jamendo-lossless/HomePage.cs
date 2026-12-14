namespace JamendoLossless;
internal static class HomePage
{
    public const string Html = """
<!doctype html><html lang="zh-CN"><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><title>Jamendo FLAC 下载</title>
<style>body{font:16px system-ui;max-width:850px;margin:40px auto;padding:0 20px;background:#faf8f2;color:#24231f}button,input{font:inherit;padding:10px;border:1px solid #ccc;border-radius:6px}button{cursor:pointer;background:white}li{margin:18px 0}#status{white-space:pre-wrap;background:white;padding:18px}a{color:#a33629}small{display:block;color:#666;margin:6px 0}</style>
<h1>Jamendo FLAC 下载</h1><p>这里仅搜索 Jamendo 独立艺人曲库，没有接入网易云、QQ 音乐等国内平台。中文流行歌和商业热门歌曲通常搜不到。仅下载官方允许的完整 FLAC；不转码、不降级。</p>
<p>第一次使用可先试已验证曲目：<button id="example" type="button">Shearer — Dummy（31427）</button><small>点击后查看许可，再选择“下载并校验 FLAC”，完成后保存文件。此示例曾验证成功，当前可用性仍以官方响应为准。</small></p>
<form id="search"><input id="query" maxlength="150" placeholder="试试 Shearer 或 Josh Woodward" required><button>搜索歌曲</button></form><p>也可直接输入 Jamendo 歌曲 ID：<input id="trackId" type="number" min="1" placeholder="31427"><button id="lookup">查看歌曲</button><small>ID 显示在本页搜索结果中，也可从 Jamendo 官方链接 /track/31427 获取。网易、QQ 的歌曲 ID 不能在这里使用。</small></p>
<ol id="results"></ol><div id="status" role="status">下载后核对响应长度、实测时长和 FLAC 编码，并完整解码。SHA-256 用于识别文件；官方未提供校验值。FLAC 不证明原录音从未有损转码。</div>
<script>
const list=document.querySelector('#results'),status=document.querySelector('#status');function node(tag,text){const n=document.createElement(tag);n.textContent=text;return n;}
async function json(url,options){const r=await fetch(url,options);const j=await r.json();if(!r.ok)throw Error(j.title||'请求失败');return j;}
function show(rows){list.replaceChildren();for(const t of rows){const li=node('li',t.title+' · '+(t.artist||('艺人 ID '+t.artistId)));const b=node('button','查看许可与下载');b.onclick=()=>detail(t.id,li);li.append(node('small','曲目 ID '+t.id+' · '+t.durationSeconds+' 秒'),b);list.append(li);}}
async function detail(id,li){status.textContent='读取官方许可与权限…';try{const t=await json('/tracks/'+id);li.replaceChildren(node('strong',t.title+' · '+t.artist));const url=new URL(t.licenseUrl||'https://creativecommons.org');if(url.hostname==='creativecommons.org'){const a=node('a','许可：'+(t.licenseTerms.join(' / ')||url.pathname));a.href=url.href;a.target='_blank';a.rel='noopener noreferrer';li.append(node('br',''),a);}const b=node('button','下载并校验 FLAC');b.disabled=!(t.available&&t.downloadable&&t.licenseUrl);b.onclick=async()=>{b.disabled=true;status.textContent='下载并完整解码中，请保持页面打开…';try{const r=await json('/downloads',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({trackId:id})});status.replaceChildren(node('p',r.track.title+' · '+r.sampleRate+' Hz · '+r.bitsPerSample+' bit · '+r.durationSeconds.toFixed(1)+' 秒 · '+(r.bytes/1048576).toFixed(1)+' MiB'));const a=node('a','保存 FLAC 文件');a.href=r.fileUrl;a.download=id+'.flac';status.append(a,node('p','SHA-256：'+r.sha256));}catch(e){status.textContent=e.message;}finally{b.disabled=false;}};li.append(node('small','请遵守以上艺人许可（包括署名、非商业或禁止改编等条款）。'),b);status.textContent=b.disabled?'官方未允许下载或资源不可用。':'可请求官方 FLAC；实际是否可用以完整验证结果为准。';}catch(e){status.textContent=e.message;}}
document.querySelector('#search').onsubmit=async e=>{e.preventDefault();status.textContent='搜索中…';try{const rows=await json('/search?query='+encodeURIComponent(document.querySelector('#query').value));show(rows);status.textContent=rows.length?'选择曲目查看许可。':'没有找到曲目。';}catch(e){status.textContent=e.message;}};
document.querySelector('#lookup').onclick=()=>{const id=Number(document.querySelector('#trackId').value);if(!Number.isSafeInteger(id)||id<=0){status.textContent='请输入有效歌曲 ID';return;}const li=node('li','');list.replaceChildren(li);detail(id,li);};
document.querySelector('#example').onclick=()=>{document.querySelector('#trackId').value='31427';document.querySelector('#lookup').click();};
</script></html>
""";
}
