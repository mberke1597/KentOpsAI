# web

Owner: Berke. React + TypeScript + Vite UI for KentOps AI. Phase 2 is a bare incident page (open incidents, Turkish
summary, confidence, live updates over SignalR). The executive dashboard comes in Phase 5.

## Layout

- `src/api/`: BFF client (`/bff/incidents`, `/bff/incidents/{id}`) and wire types from `contracts/bff-api.openapi.yaml`.
- `src/realtime/`: SignalR hub `/bff/hubs/ops`. Incident events invalidate the `["incidents"]` and `["incident", id]`
  queries. `useOpsHub()` returns `live | connecting | offline`.
- `src/pages/IncidentsPage.tsx`: the page (list on the left, detail on the right).
- `src/i18n/tr.ts`: every user-visible string (Turkish). Do not inline UI text in components.
- `src/lib/`: number padding and percent helpers, open-incident selection.
- `src/App.tsx`: routes. `/` shows the page, `/incidents/:id` selects an incident.

UI uses Astryx components and tokens only (see `AGENTS.md`): no raw `<div>`/`<span>`, no raw hex or px values.

## Commands

```powershell
npm ci            # install from package-lock.json
npm run dev       # Vite on :5173; /bff is proxied to http://localhost:8080 (ws enabled)
npm run lint      # oxlint
npm test          # Vitest + Testing Library (jsdom)
npm run build     # tsc -b && vite build -> dist/
npx astryx doctor --built dist   # run before delivering a build
```

For local dev against the cluster, port-forward the BFF first: `kubectl -n kentops port-forward svc/bff 8080:8080`.

## Docker

`web/Dockerfile` (build context `web/`): a `node:22-alpine` build stage, then `nginxinc/nginx-unprivileged:1.27-alpine`
serving `dist/` on port 8080 with `nginx.conf` (SPA fallback, gzip, cache for hashed assets). There is no `/bff` proxy in
nginx: the ingress routes `/bff` to the BFF.

```powershell
docker build -t kentops/web:dev web
```

The deployment manifests are in `infra/platform/web/`.
