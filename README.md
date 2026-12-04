# ModularBlazor.Readers

[العربية](README.ar.md)

The public read side of ModularBlazor: a standalone cloud service that serves **published** posts. The on-prem newsroom
(the `Module.Readers` exporter) feeds it one way, through a message broker. The service never calls the newsroom, and
nothing unpublished reaches it.

```
on-prem broker: integration ─► readers-bridge (queue) ─shovel─► cloud broker: readers ─► readers-api (queue)
                                                                                              │
                                      Site / browsers ◄── CDN ◄── Readers.Api ◄── Postgres + Redis
```

| Project | What it is |
|---|---|
| `src/Readers.Api` | The service: ingest, the read model, the public API |
| `src/Readers.Contracts` | The wire format: the envelope and the `readers.*.v1` records. The exporter keeps its own copy |
| `tests/Readers.Api.Tests` | Tests against real Postgres, Redis and RabbitMQ (needs Docker) |
| `playground/` | Containers, the bridge, and a sample publisher in Arabic and English |

```powershell
dotnet test ModularBlazor.Readers.slnx
```

## Playground

Each command in its own terminal, from the repository root:

```powershell
./playground/up.ps1
```

```powershell
./playground/run-api.ps1
```

```powershell
./playground/publish.ps1 demo
```

Then open `http://demo.localhost:5610/v1/home?culture=ar` (or `en`). The second site, `other.localhost`, stays empty.
The other steps are `publish.ps1 update` (the old address answers 301), `rename` (the section's name) and `unpublish`
(410). `run-api.ps1 -Direct` skips the bridge and consumes the on-prem broker's own exchange.

Ports (loopback only): API 5610, Postgres 55610, Redis 55611, cloud RabbitMQ 55612/55613, on-prem RabbitMQ 55614/55615.
`up.ps1` writes random passwords to `playground/.env`, which git ignores. To remove everything:
`docker compose --project-directory playground down -v`.

## API

The tenant comes from the request's **host** (the hosts in the site settings). A server (the Site module) can instead
send `X-Tenant: {tenant}` with `X-Readers-Key: {secret}`. `X-Tenant` without the right secret is `401`; an unknown
host is `404`. An app that calls a shared API host (not the site's own) names the site in `X-Readers-Site: {site host}`:
it is read exactly like the host, so it needs no secret and grants nothing more.

| Request | Answer |
|---|---|
| `GET /v1/resolve?path=&culture=` | `200 {publicId, culture}`, `301` + `Location` (an earlier address), `410` (removed), `404` |
| `GET /v1/posts/{publicId}?culture=` | The document (JSON, without views) |
| `GET /v1/posts/{publicId}/html`, `/amp` | The rendered view; `404` when there is none |
| `GET /v1/home?culture=&take=&cursor=` | `{items: [card], next}`, newest first; `take` 1–50, default 20 |
| `GET /v1/sections/{id}/posts`, `/v1/topics/{conceptId}/posts`, `/v1/authors/{id}/posts` | The same shape |
| `GET /v1/categories/{id}/posts` | The same shape, for a category |
| `GET /v1/posts/{publicId}/blocks?culture=` | The body as structured blocks for apps (see "Blocks"); `404` when the exporter sent none |
| `GET /v1/posts/{publicId}/related?culture=&take=` | `{items: [card]}`: 2 points per shared topic, 1 per shared category, +0.5 same section, −0.5 archived; topped up with the section's newest; `take` 1–20, default 6 |
| `GET /v1/site?culture=` | `{name, names, culture, defaultCulture, cultures, branding {logoUrl, primaryColor, accentColor}, navigation [{kind, id, name}]}`; `404` before site settings arrive |
| `GET /v1/sections?culture=` | `{items: [{id, name, posts, latestAt, inNavigation}]}`: sections with live posts, the navigation's first |
| `GET /v1/sitemap.xml`, `/v1/news-sitemap.xml` | Addresses on the site's first host; news covers 48 hours |
| `GET /health/live`, `/health/ready` | Ready needs Postgres and Redis; without the broker it is `Degraded` (reads still work) |

### Reader formats (measurement)

Personalized Formatter F3. A post's page on the site may show another **format** (a DynamicFields page display,
`full` or `full-{name}`); in the `measure` consent mode of the site settings, a browser whose reader agreed sends one
beacon a view. Nothing identifies the reader: no id, no cookie, and the client address is used only for the rate limit.

| Request | Answer |
|---|---|
| `POST /v1/formats/beacon` | Anonymous; `text/plain` or JSON, at most 1 KB: `{publicId, format, device, depthBucket, completed}` (`device` mobile/tablet/desktop; `depthBucket` 0 under 25%, 1 under 50%, 2 under 75%, 3 under 100%, 4 the end). `204`, also when it is dropped (another mode, a format not allowed, an unknown post); `400` malformed; `429` above `Readers:Formats:BeaconsPerMinute` per address. Tenant from the host, else the `Origin` |
| `GET /v1/formats/aggregates?since=yyyy-MM-dd` | Server only (`X-Tenant` + `X-Readers-Key`). `{minImpressions, items: [{day, kind, category, device, format, impressions, completions, depth[5]}]}` per day × post kind × primary category × device × format, only rows with at least `Readers:Formats:MinImpressions` impressions. `since` defaults to 30 days back, at most 400 |

Rows are kept `Readers:Formats:RetentionDays` days. The formats settings come in `readers.site-settings-changed.v1` as
`formats: {consent, exploration, allowed}` (a site whose settings carry none records nothing).

Without `culture`, the browser's `Accept-Language` chooses, then the site's default culture. `ar-EG` falls back to `ar`.

A card is `publicId, title, summary, permalink, leadMedia, publishedAt, section, kind, readingMinutes, archived`. Media
carry `sizes` (Storage renditions, smallest first) when the exporter sent them. An **archived** post is public but
frozen: it is read and listed as usual and searched in the Archive scope.

### Blocks

`views.blocks` in an upsert (and `GET .../blocks`) is a JSON object the exporter builds from the post document, for
native apps. The cloud keeps it as it comes (an object, at most 2 MB). Shape, version 1:

```jsonc
{ "v": 1, "blocks": [
  { "type": "heading", "level": 2, "text": "..." },
  { "type": "paragraph", "spans": [ { "text": "...", "bold": true, "italic": false, "href": "https://..." } ] },
  { "type": "image", "mediaId": "f-1", "caption": "...", "credit": "..." },      // mediaId points into the document's media
  { "type": "gallery", "mediaIds": ["f-1", "f-2"], "caption": "..." },
  { "type": "quote", "text": "...", "cite": "..." },
  { "type": "list", "ordered": false, "items": [ [ { "text": "..." } ] ] },      // each item is spans
  { "type": "embed", "provider": "youtube", "url": "https://..." },
  { "type": "video", "url": "https://...", "posterMediaId": "f-3" },
  { "type": "divider" }
] }
```
An app shows what it knows and skips other types; with no blocks it falls back to `/html`.

### Caching

- A post's `ETag` is `"{publicId}-{culture}-{version}"`, with `.{n}` added after the n-th rename since that version. A
  list's ETag is a hash of its items'. `If-None-Match` gives `304`.
- `Cache-Control: public, max-age=60, s-maxage=300, stale-while-revalidate=600`. Answers to `X-Tenant` calls are
  `private, max-age=60`: **do not send them through a CDN**.
- `Surrogate-Key`: a post answers with `post:{id}`; a list with its own key (`home`, `section:{id}`, `topic:{id}`,
  `author:{id}`) and a `post:{id}` per item; the sitemaps with `sitemap`; everything with `site`.
- The Redis output cache is keyed by tenant. Each change evicts its tags and calls `ICdnPurger` (R1 has none). The
  purge is stored in the change's transaction, retried until it works, and run a second time a few seconds later for a
  response that was being built or stored during the change.

## How events are applied

- The envelope `id` goes to an inbox in the same transaction as the change, so a second delivery does nothing.
- An upsert is applied only when its `version` is newer than the stored document and every removal of it.
- A removal also applies at the **same** version: a takedown is never the event that is dropped. It is remembered for
  good, so a late upsert cannot bring the post back. A newer version publishes it again. Nothing of a removed document
  is kept except its addresses.
- Events of one post are serialized across replicas.
- Site settings and renames carry no version: the newer `occurredAt` wins. Branding colors that are not `#RRGGBB`, a logo
  that is not an https URL and navigation entries other than sections and categories are dropped.
- `readers.concepts-changed.v1` (`{concepts: [{id, labels: {culture: {preferred, alternate, hidden}}, related, retired}]}`,
  at most 500 a batch) keeps each concept's labels for search; per concept the newer `occurredAt` wins.
- A host another tenant already has is not taken over; the claim is logged as an error.
- An event that can never be applied (unreadable, no usable id, a permalink that leaves the site) goes to
  `readers-api.dead` at once. Another failure is retried (`readers-api.retry`) and then dead-lettered. While Postgres is
  unavailable, events go back on the queue and no attempt is counted.

## Configuration

| Key | Meaning | Default |
|---|---|---|
| `ConnectionStrings:readers`, `:redis` | Required | |
| `ConnectionStrings:rabbitmq` | `amqp://…`; empty turns ingest off | |
| `Readers:ServerSecret` | Enables `X-Tenant`; at least 32 characters | off |
| `Readers:Ingest:Exchange` | `readers` (behind the bridge) or `integration` (bind the on-prem broker directly) | `readers` |
| `Readers:Ingest:Queue`, `:BindingKey`, `:DeadLetterExchange` | | `readers-api`, `readers.#`, `readers.dlx` |
| `Readers:Ingest:MaxAttempts`, `:RetryDelay` | | `5`, `00:00:30` |
| `Readers:Cache:OutputCacheDuration` | Also the longest a missed eviction can show | `00:01:00` |
| `Readers:RateLimit:IpBurst`, `:IpPerSecond` | Per client address, per replica | `100`, `20` |
| `Readers:RateLimit:TenantBurst`, `:TenantPerSecond` | Per tenant, per replica | `2000`, `1000` |
| `Readers:Formats:MinImpressions` | Aggregates below this many impressions are not answered | `30` |
| `Readers:Formats:RetentionDays` | How long format counts are kept | `400` |
| `Readers:Formats:BeaconsPerMinute` | Beacons per client address, per replica | `30` |
| `Readers:Cors:AllowHttpOrigins` | Browsers may read only from the tenant's hosts over https; this adds http, for local use | `false` |
| `Readers:Proxy:UseForwardedHeaders`, `:KnownNetworks` | **Set behind a proxy or CDN**, or all readers share one address's limit | off |
| `Readers:Database:Migrate` | Apply migrations at startup | `true` |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | Exports traces, metrics and logs | off |

## The bridge in production

[playground/bridge-setup.sh](playground/bridge-setup.sh) is the recipe:

1. On the **cloud** broker, create the exchange `readers` and the queue `readers-api` bound with `readers.#` (starting
   the service once does this), and a user for the bridge that may only publish to `readers`.
2. On the **on-prem** broker, create the durable queue `readers-bridge`, bound to `integration` with `readers.#`.
3. Add a dynamic shovel on the on-prem broker from the **queue** `readers-bridge` to the cloud exchange `readers`, with
   `ack-mode: on-confirm`. The connection is outbound from on-prem only. Use `amqps://` between sites.

Do not let the shovel read from the exchange: it would use a temporary queue and lose the events published while the
link is down. Create the cloud queue before the first event, because a broker drops what no queue is bound for.

Keep Postgres, Redis and the brokers off the public internet.
