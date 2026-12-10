FROM node:22-alpine AS dependencies

# Keep dependency installation cached when only upstream application source changes.
RUN npm install --global pnpm@9.15.9
WORKDIR /app
COPY upstream/package.json upstream/pnpm-lock.yaml ./
RUN pnpm install --frozen-lockfile --prod --ignore-scripts

FROM node:22-alpine AS runtime

RUN apk add --no-cache tini
ENV NODE_ENV=production \
    HOST=0.0.0.0 \
    PORT=3000
WORKDIR /app

COPY --from=dependencies --chown=node:node /app/node_modules ./node_modules
COPY --chown=node:node upstream/ ./

USER node
EXPOSE 3000

# Check that the HTTP service serves its own landing page, not just that the port is open.
HEALTHCHECK --interval=10s --timeout=3s --start-period=60s --retries=5 CMD ["node", "-e", "fetch('http://127.0.0.1:3000/').then(async response => { const body = await response.text(); process.exit(response.ok && body.includes('网易云音乐 API Enhanced') ? 0 : 1) }).catch(() => process.exit(1))"]

ENTRYPOINT ["/sbin/tini", "--"]
CMD ["node", "app.js"]
