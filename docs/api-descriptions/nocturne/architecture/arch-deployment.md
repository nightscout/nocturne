---
displayName: Deployment topology
standalone: true
---
The services of a published Nocturne instance and how traffic reaches them. Both diagrams are generated from the Aspire publish output, so they match the Docker Compose bundle attached to each release.

## Services

<!-- diagram: published-services.mmd -->

| Service | Role |
| --- | --- |
| `caddy` | Terminates TLS and passes traffic to the gateway. |
| `gateway` | The YARP reverse proxy. It routes each request by path. |
| `nocturne-api` | This API. |
| `nocturne-web` | The SvelteKit web app and its server side. |
| `nocturne-postgres-server` | PostgreSQL. Holds all tenant data. |
| `watchtower` | Updates the containers when a new image is published. |

## Routing

<!-- diagram: published-routing.mmd -->

The gateway sends these paths directly to `nocturne-api`:

- `/api/oauth`, `/api/auth/oidc` and `/api/auth/platform-access`
- `/.well-known`
- `/openapi` and `/scalar`
- `/pebble`
- `/hubs`, the SignalR hubs
- `/api/v1`, `/api/v2` and `/api/v3`, only for a request that has no `Cookie` header

Every other path goes to `nocturne-web`. Its server side forwards most `/api` requests to `nocturne-api`, answers a few itself, and renders the app for the rest. The diagram is the full list of paths, but it does not show the `Cookie` rule.

A request to `/api/v1`, `/api/v2` or `/api/v3` that has a `Cookie` header goes to `nocturne-web`, as other `/api` requests do. The gateway makes this decision, so your own reverse proxy in front of the gateway needs no rule for it. The proxy must pass the `Cookie` header on unchanged.
