# Build context: web/. Stage 1 builds the Vite bundle, stage 2 serves dist/ as a non-root nginx.
# Build locally: docker build -t kentops/web:dev web

FROM node:22-alpine AS build
WORKDIR /app
COPY package.json package-lock.json ./
RUN npm ci
# public/map/istanbul.pmtiles (offline basemap, ~36 MB, not in git) is copied into dist/map by Vite when present:
# run web/scripts/fetch-map.ps1 (or .sh) before building the image. Without it the map shows a Turkish fallback.
COPY . .
RUN npm run build

FROM nginxinc/nginx-unprivileged:1.27-alpine AS runtime
# Listens on 8080 as uid 101; no /bff proxy here, the ingress routes /bff to the BFF.
COPY nginx.conf /etc/nginx/conf.d/default.conf
COPY --from=build /app/dist /usr/share/nginx/html
USER 101
EXPOSE 8080
