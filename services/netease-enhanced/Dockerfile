FROM node:22-alpine

RUN apk add --no-cache tini \
    && npm install --global pnpm@9.15.9
ENV NODE_ENV=production
WORKDIR /app
COPY --chown=node:node upstream/ ./
USER node
RUN pnpm install --frozen-lockfile --prod --ignore-scripts
ENV HOST=0.0.0.0 PORT=3000
EXPOSE 3000
ENTRYPOINT ["/sbin/tini", "--"]
CMD ["node", "app.js"]
