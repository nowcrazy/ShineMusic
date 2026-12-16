import http from 'node:http'
import path from 'node:path'
import { readFile } from 'node:fs/promises'
import { readConfig, configureTunnel } from './config.mjs'

const escape = value => String(value).replaceAll('&', '&amp;').replaceAll('<', '&lt;').replaceAll('>', '&gt;').replaceAll('"', '&quot;')

export function createSetupServer({ stateDirectory, nonce }) {
  if (!/^[a-zA-Z0-9_-]{24,}$/.test(nonce)) throw Error('本机配置页面缺少随机访问密钥')
  const base = '/setup/' + nonce
  return http.createServer(async (req, res) => {
    const send = (status, body) => res.writeHead(status, { 'Content-Type': 'text/html; charset=utf-8', 'Cache-Control': 'no-store',
      'Referrer-Policy': 'same-origin', 'X-Frame-Options': 'DENY', 'X-Content-Type-Options': 'nosniff',
      'Content-Security-Policy': "default-src 'none'; style-src 'unsafe-inline'; form-action 'self'; base-uri 'none'; frame-ancestors 'none'" }).end(body)
    const localOrigin = `http://127.0.0.1:${res.socket.localPort}`
    if (req.headers.host !== new URL(localOrigin).host || (req.headers.origin && req.headers.origin !== localOrigin)) return send(403, '禁止跨站访问')
    if (req.url !== base && req.url !== base + '/') return send(404, '未找到页面')
    try {
      let message = ''
      if (req.method === 'POST') {
        if (req.headers.origin !== localOrigin || !req.headers['content-type']?.startsWith('application/x-www-form-urlencoded')) return send(403, '请从本机配置页面提交')
        let size = 0
        const chunks = []
        for await (const chunk of req) {
          size += chunk.length
          if (size > 8192) return send(413, '输入内容过长')
          chunks.push(chunk)
        }
        const fields = new URLSearchParams(Buffer.concat(chunks).toString('utf8'))
        await configureTunnel(stateDirectory, fields.get('domain'), fields.get('token'))
        message = '配置已保存，服务会自动连接。刷新此页可查看运行状态。'
      } else if (req.method !== 'GET') return send(405, '不支持此请求')
      const config = await readConfig(stateDirectory)
      let status = '服务正在启动'
      try { status = JSON.parse(await readFile(path.join(stateDirectory, 'status.json'), 'utf8')).message } catch {}
      return send(200, `<!doctype html><html lang="zh-CN"><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><title>ShineMusic 外网访问设置</title>
<style>body{font:16px/1.7 system-ui;max-width:760px;margin:50px auto;padding:0 24px;color:#17212e}label{display:block;margin:20px 0}input{display:block;box-sizing:border-box;width:100%;padding:12px;font:inherit;border:1px solid #abb4c0;border-radius:6px}button{background:#2463cf;border:0;color:white;padding:12px 24px;border-radius:6px;font:inherit}code{background:#edf1f6;padding:4px 8px;overflow-wrap:anywhere}a{color:#1857bc}.note{padding:14px 20px;background:#edf3ff;border-radius:8px}</style>
<h1>ShineMusic 外网访问设置</h1><p>这台 Mac 承载网站。固定网址和连接令牌来自你的 ngrok 免费账号。</p>
<p class="note">${escape(message || status)}</p>
<ol><li><a href="https://dashboard.ngrok.com/signup" target="_blank" rel="noreferrer">注册或登录 ngrok</a>。</li>
<li>在 <a href="https://dashboard.ngrok.com/domains" target="_blank" rel="noreferrer">Domains</a> 查看分配给账号的域名。</li>
<li>在 <a href="https://dashboard.ngrok.com/get-started/your-authtoken" target="_blank" rel="noreferrer">Your Authtoken</a> 复制连接令牌，填写下方表单。</li></ol>
<form method="post" action="${base}" autocomplete="off"><label>固定网址<input required name="domain" type="text" value="${escape(config.publicOrigin || '')}" placeholder="https://分配的名称.ngrok-free.app"></label>
<label>连接令牌<input required name="token" type="password" autocomplete="new-password" minlength="12" maxlength="2048"></label><button>保存并连接</button></form>
<p>令牌仅写入本机私有配置文件。这里不会显示已经保存的令牌。</p>
${config.publicOrigin ? `<p>固定入口 <a href="${escape(config.publicOrigin)}" target="_blank" rel="noreferrer">${escape(config.publicOrigin)}</a></p>` : ''}
<p>朋友进入后台前需要填写访问码 <code>${escape(config.accessCode)}</code>，随后再使用后台账号登录。</p>
<p>免费计划每月含 1 GB 出站流量和 20,000 次 HTTP 请求。Mac 需要保持开机、联网并登录用户。接电防休眠已随托管服务启用，合盖和手动睡眠仍可能中断访问。</p></html>`)
    } catch {
      return send(400, '保存失败。请检查域名和连接令牌格式，然后返回重试。')
    }
  })
}
