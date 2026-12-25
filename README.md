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

Live messages: after `publish.ps1 demo`, run a reader in its own terminal, then `publish.ps1 breaking` or `new`:

```powershell
./playground/listen.ps1
```

It follows breaking news and the sports section. For a second replica, start `./playground/run-api.ps1 -Port 5620` (replicas
that start together take turns migrating; see "Database migrations") and point a second reader at it:
`./playground/listen.ps1 -Api http://127.0.0.1:5620`. Both readers get each message, whichever replica ingested it.

Search runs against the playground's OpenSearch: `POST http://demo.localhost:5610/v1/search` with
`{"q": "البطولة", "culture": "ar"}`. The first search of a site makes its index and queues its posts. `run-api.ps1 -NoSearch`
runs without it (search answers 503).

Ports (loopback only): API 5610, Postgres 55610, Redis 55611, cloud RabbitMQ 55612/55613, on-prem RabbitMQ 55614/55615,
OpenSearch 55616 (security plugin off, so loopback only).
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
| `GET /v1/authors/{id}?culture=` | `{id, name, bio, photoUrl, links: [{label, url}], slug}`: the author's record, by any id the posts name them by (`/posts` then lists the posts of all their names); without a record only the name their live posts show; `404` when neither exists |
| `GET /v1/categories/{id}/posts` | The same shape, for a category |
| `GET /v1/posts/{publicId}/blocks?culture=` | The body as structured blocks for apps (see "Blocks"); `404` when the exporter sent none |
| `GET /v1/posts/{publicId}/related?culture=&take=` | `{items: [card]}`: 2 points per shared topic, 1 per shared category, +0.5 same section, −0.5 archived; topped up with the section's newest; `take` 1–20, default 6 |
| `GET /v1/site?culture=` | `{name, names, culture, defaultCulture, cultures, branding {logoUrl, primaryColor, accentColor}, navigation [{kind, id, name}]}`; `404` before site settings arrive |
| `GET /v1/sections?culture=` | `{items: [{id, name, posts, latestAt, inNavigation}]}`: sections with live posts, the navigation's first |
| `GET /v1/sitemap.xml`, `/v1/news-sitemap.xml` | Addresses on the site's first host; news covers 48 hours |
| `POST /v1/search` | Federated search (see "Search"); `503` when search is not configured or OpenSearch is away |
| `GET /v1/search/suggest?q=&culture=` | `{topics: [{id, label}], posts: [{publicId, title}]}` as the reader types; at most 5 of each |
| `GET /.well-known/assetlinks.json`, `/.well-known/apple-app-site-association` | At the site host's root: the files that open the site's links in its apps (see "App links"); `404` when the tenant has none |
| `GET /v1/live/missed?after=&follow=&culture=&take=` | `{items: [message], latest, more}`: what was sent after a number (see "Live") |
| WebSocket `/hubs/readers` | Anonymous SignalR hub: follow, and be told (see "Live") |
| `GET /health/live`, `/health/ready` | Ready needs Postgres and Redis; without the broker or OpenSearch it is `Degraded` (reads still work) |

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
carry `sizes` (Storage renditions, smallest first) when the exporter sent them.

A **withdrawn file** (a takedown in the newsroom) arrives as media with `url: null` and
`withdrawn: {reason, at}` (`legal`, `rights` or `editorial`); `id`, `role`, `width` and `height` stay. The service
never serves an address, alternative text or sizes for it, whatever the event carries, in posts and in cards
(`leadMedia`). Its blocks carry `url: null` and `withdrawn` too. Apps drop their cached copies of that id and show a
placeholder. The upsert purges the post's keys like any other; copies already in browsers and apps cannot be recalled
by the service. An **archived** post is public but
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
  // A withdrawn file's image, video or audio block: no address, no caption or credit.
  { "type": "image", "mediaId": "f-4", "url": null, "width": 1200, "height": 675, "withdrawn": { "reason": "legal", "at": "..." } },
  { "type": "divider" }
] }
```
An app shows what it knows and skips other types; with no blocks it falls back to `/html`.

### Search

One query over the site's published posts in one culture. **Current** posts and the **Archive** (archived posts) are
scopes of the same search: by default both, the archive ranked lower. Readers never call OpenSearch; results are the
read model's current cards, so a removed post never shows even while the index catches up.

```jsonc
// POST /v1/search
{ "q": "كرة القدم", "culture": "ar", "scope": "all|current|archive", "section": "u-12", "kind": "News",
  "year": 2026, "topic": 40, "take": 20, "cursor": null }
// 200 (Cache-Control: no-store)
{ "query": "...", "culture": "ar", "total": 37, "fuzzy": false,
  "items": [ { "post": { /* card */ }, "title": [ { "text": "...", "hit": true } ], "snippet": [ /* runs, or null */ ] } ],
  "next": "cursor or null",
  "topics": [ { "id": 40, "label": "كرة القدم" } ],             // concepts the query names
  "facets": { "sections": [ { "id", "name", "count" } ], "kinds": [], "topics": [], "years": [],
              "current": 30, "archive": 7 } }                     // first page only; each ignores its own filter
```

- **Arabic:** text is folded like Keywords' `TextKey` (hamza and alef forms, ى→ي, diacritics, tatweel, Arabic-Indic
  digits) and indexed twice: exact words and light stems (`arabic_stem`), so `لاعب` finds `اللاعبون`. The stem field
  also reads each word without an attached ب، ل، ك، ف or و (when three letters remain), so `ركلات` finds `بركلات`, and
  `بطولة` still finds both `بطولة` and `بالبطولة`. ة and ه stay apart in the exact field, but the stemmer drops either
  ending, so `مكتبه` finds `مكتبة` and the exact spelling ranks first. English uses a light English stemmer. The query is
  folded the same way.
- **Index versions:** a change of the analysis raises the mapping version. At start, and when a tenant is first
  searched, a tenant whose alias names an older version gets a new, empty index, the alias moves to it, the old one is
  dropped and every post is queued again; until they are written, search finds fewer posts.
- **Concepts:** a query that names a Keywords concept by any label (preferred, alternate, hidden; in the culture) boosts
  posts tagged with it, adds its other labels as phrases and gives its related concepts a small boost. Labels come from
  `readers.concepts-changed.v1` and reach search within `Readers:Search:ConceptCacheDuration`, with nothing to reindex.
- **Ranking (v1):** BM25 on title ×3, keyword labels ×2, summary ×2, body; exact phrases ×2; × 1 to 1.5 for recency
  (180-day decay); archived × 0.5. Queries of up to 3 words need every word, longer ones 75%.
- **Typos:** when the exact words find fewer than 3 posts, the search runs again allowing edits in words of 4+ letters
  and keeps whichever found more (`fuzzy: true`).
- **Paging:** `cursor` (`search_after`), `take` 1–50; `q` 1–200 characters. The per-address rate limit applies.
- **Index:** one per tenant (`{prefix}-{tenant}-{hash}-v{n}` behind an alias), published posts only, one document per
  post and culture with the body as plain text (scripts and markup dropped). Ingest writes a `search_queue` row with each
  change; a worker writes every live culture of the post again (with its version) and deletes the rest. A tenant's
  index is made, and all its posts queued, the first time search sees it. The code is in `src/Readers.Search`, with no
  web or database dependency, ready to move into Module.Search.

### Live

`/hubs/readers` is an anonymous SignalR hub (WebSockets only). The site is known as for the API: the host, or
`X-Readers-Site`, or, for a page that calls a shared API host, its `Origin`. A request with an `Origin` that is not one
of the site's hosts is refused (`403`); apps and servers send none.

| Call | |
|---|---|
| `Follow(kind, id)` | `kind` is `breaking` (`id` null), `section`, `topic` (a concept id) or `author`. Only what a live post of the site is listed under; at most 50 per connection |
| `Unfollow(kind, id)` | |

These two are all a client can call: nothing it sends reaches another client. A refused call fails with `unknown`,
`limit` or `rate`.

The server calls `message` on the client:

```jsonc
{ "seq": 1796525934928000, "type": "breaking|published", "publicId": "p_1", "culture": "ar",
  "title": "...", "url": "https://news.example.com/news/...", "kind": "News", "sentAt": "..." }
```

- **`breaking`** is the newsroom's "Send as breaking" (`readers.breaking.v1`). It goes to `breaking` followers and to
  followers of the post's section, topics and authors. The sender's name is not passed on. News older than the
  retention (a bridge that was down) or of a removed post is not sent.
- **`published`** goes to followers of the post's section, topics and authors the first time the post appears in a
  language, if it was published within the retention. Edits, renames, resyncs, a return after a removal and archived
  posts send nothing. A post in two languages sends one message for each.
- The message is small on purpose: the client reads the post through the API. `title` is at most 300 characters.

What a client must do:

1. Connect with WebSockets and **skip negotiation** (otherwise several replicas need sticky sessions).
2. After every connection, send its follows again: the server keeps none. Follows live on the device.
3. Then read `GET /v1/live/missed?after={seq}&follow=breaking&follow=section:u-12` until `more` is false; `latest` is
   the next `after`. Without `follow` it returns everything of the site. Do the same when the server calls `resync`
   (no arguments): its backplane was away and a message may have passed the client by. Spread these reads by a few
   seconds.
4. **Drop numbers already seen.** A message arrives once per matching follow, and can be sent again after a failure.
   `seq` grows within a site but is not gapless; replicas send side by side, so ask `missed` from a little earlier than
   the highest number seen (the playground's reader asks 10 seconds back: `latest - 10000 * 1000`).

Messages are kept `Readers:Live:Retention` (24 hours) in one Redis stream per site. They are queued in Postgres with
the ingest transaction and retried while Redis is away. The SignalR Redis backplane carries them to the clients of
every replica. `missed` is `no-store`, leaves out posts removed since, and answers `503` while Redis is away.

**Limits** (per replica; `Readers:RateLimit:Enabled=false` turns the connection and call limits off):

- Open connections per client address (`429` above it). New connections also take from the API's per-address and
  per-site token buckets.
- Follow and unfollow calls per connection; refused with `rate`, and the connection is closed if it goes on.
- A connection that follows nothing, or sends not even a ping, for 60 seconds is closed.
- A client frame is at most 4 KB.

Behind a proxy or CDN, allow WebSockets on `/hubs/readers` and set `Readers:Proxy` (below), or all readers share one
address's connection limit. Many readers behind one address (a mobile carrier) may need a higher
`Readers:Live:ConnectionsPerIp`.

Web push and device push are not part of this.

### App links

A site's links open in its Android and iOS apps when its hosts answer two files, which Readers.Api serves from
`Readers:Apps:{tenant}`:

```jsonc
"Readers": { "Apps": { "{tenant}": {
  "AndroidPackage": "net.example.news",
  "AndroidSha256": [ "AB:CD:…" ],          // the app signing key's SHA-256 (Play Console → App signing), 32 bytes
  "IosAppIds": [ "ABCDE12345.net.example.news" ] // {TeamId}.{BundleId}
} } }
```

- `/.well-known/assetlinks.json` (Android, `handle_all_urls`) and `/.well-known/apple-app-site-association` (iOS; every
  path except `/v1/*`, `/.well-known/*`, the sitemaps (`/sitemap*.xml`, `/news-sitemap.xml`), the feeds (`/*/feed.xml`,
  `/*/atom.xml`), `robots.txt` and `llms.txt`). Both are `application/json`, cached like the
  rest, `404` for a tenant without that app. A bad entry stops the service at start.
- Whatever answers the site's hosts (CDN, Site) must send these two paths to Readers.Api **without a redirect**, with the
  site's host (or `X-Readers-Site: {host}`). Module.Site does this when `Site:ReadersApiUrl` is set.
- The app declares the host: Android in its manifest (`autoVerify`), iOS in its `applinks:` associated domain.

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
- `readers.author-changed.v1` (`{key, ids, names: {culture: name}, bios: {culture: text}, photoUrl, links: [{label, url}], slug, removed}`):
  an author's public record; `ids` are the ids documents name them by, one a name. The newest event of a `key` wins, and
  `removed` leaves only what the posts show.
- `readers.concepts-changed.v1` (`{concepts: [{id, labels: {culture: {preferred, alternate, hidden}}, related, retired}]}`,
  at most 500 a batch) keeps each concept's labels for search; per concept the newer `occurredAt` wins.
- A host another tenant already has is not taken over; the claim is logged as an error.
- An event that can never be applied (unreadable, no usable id, a permalink that leaves the site) goes to
  `readers-api.dead` at once. Another failure is retried (`readers-api.retry`) and then dead-lettered. While Postgres is
  unavailable, events go back on the queue and no attempt is counted.

## Database migrations

Each replica applies the pending migrations when it starts. Replicas that start together take turns: the first holds a
Postgres advisory lock (on its own connection) while it creates the database if needed and migrates; the others wait
for it and then find nothing to do. EF's own migration lock is not enough on its own: in a test, six replicas migrating
an empty database at once failed with `column ... already exists`.

To migrate as a separate deployment step instead, set `Readers:Database:Migrate` to `false` on the replicas and run one
instance with it on before rolling them out, or apply a script made with
`dotnet ef migrations script --idempotent -p src/Readers.Api`.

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
| `Readers:Live:Retention` | How long messages can be read again | `1.00:00:00` |
| `Readers:Live:ConnectionsPerIp` | Open hub connections per client address, per replica | `20` |
| `Readers:Live:MaxFollows` | Follows per connection | `50` |
| `Readers:Live:CallBurst`, `:CallsPerSecond`, `:MaxRefusedCalls` | Follow and unfollow calls per connection; closed after this many refusals | `60`, `2`, `20` |
| `Readers:Live:IdleTimeout`, `:ClientTimeout` | A connection that follows nothing, or is silent | `00:01:00`, `00:01:00` |
| `Readers:Cors:AllowHttpOrigins` | Browsers may read only from the tenant's hosts over https; this adds http, for local use | `false` |
| `Readers:Proxy:UseForwardedHeaders`, `:KnownNetworks` | **Set behind a proxy or CDN**, or all readers share one address's limit | off |
| `Readers:Database:Migrate` | Apply migrations at startup (replicas take turns); `false` to run them as a separate step | `true` |
| `ConnectionStrings:opensearch` | `http(s)://user:password@host:9200`; empty turns search off | |
| `Readers:Search:IndexPrefix` | Index names start with it | `readers` |
| `Readers:Search:ConceptCacheDuration` | How long concept labels are kept in memory for query expansion | `00:01:00` |
| `Readers:Apps:{tenant}` | The tenant's apps for the app-link files (see "App links") | none |
| `Readers:Search:Refresh` | Wait until each write is searchable (tests only) | `false` |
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
