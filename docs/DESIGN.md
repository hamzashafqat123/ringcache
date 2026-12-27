# RingCache design notes

## The problem

A slow source sits behind several web servers. A cache in each server wastes memory on copies and sends one load per server to the source. When a popular key expires, thousands of requests can reach the source at once.

Two things are wanted:
1. The nodes share one large cache. Adding or removing a node disturbs only about 1/N of it.
2. However many requests arrive for a missing key, the source is asked once.

## The approach

Every node can work out which node owns a key, without asking anyone. The owner is the only one to load it, and all requests for the key meet there.

| Part | File in `src/RingCache.Core` | Job |
|---|---|---|
| Ring | `HashRing.cs`, `StableHash.cs` | Key to owner. Never changes after it is built. |
| Shared work | `SingleFlight.cs` | Many callers, one load. |
| Storage | `LruCache.cs` | Limited by bytes, with expiry. |
| Popularity | `PopularityCounter.cs` | Which foreign keys deserve a local copy. Fixed memory. |
| Read path | `CacheNode.cs` | Joins the parts together. Holds the rules for failure and staleness. |

`RingCache.Core` has no dependencies and does no network I/O. `RingCache.Node` adds HTTP.

## Data model

- **List of nodes:** a version number and `id -> url`. A node accepts only a higher version.
- **Ring:** 256 sorted positions per node, each `(position, node id)`.
- **Main cache:** `key -> (bytes, expiry)`, 64 MB. Values this node loaded as owner.
- **Hot cache:** the same shape, 8 MB. Copies of popular keys of other nodes (5 s) and values loaded because an owner was down (5 s).

Everything is in memory. A restarted node starts empty.

## A stampede

```mermaid
sequenceDiagram
    participant C as 1,000 clients
    participant A as node-1
    participant B as node-2 (owner)
    participant S as Slow source
    par half of the clients
        C->>A: GET /cache/k
        Note over A: not in cache, not mine:<br/>the first caller starts a fetch, the others join it
        A->>B: GET /peer/k (one request)
    and the other half
        C->>B: GET /cache/k
        Note over B: not in cache, mine:<br/>the first caller starts a load, the others join it
    end
    Note over B: the request from node-1 joins the same load
    B->>S: GET k (one request)
    S-->>B: value
    Note over B: store first, then end the load,<br/>so a late caller finds one or the other
    B-->>C: value
    B-->>A: value, 58 s left
    Note over A: asked for often: keep a copy for min(5 s, 58 s)
    A-->>C: value
```

## What happens when

| Event | Behaviour |
|---|---|
| A caller disconnects | Only that caller stops waiting. The load finishes and is cached, even if nobody is left. |
| The source fails or is too slow | All waiting callers get 502, on all nodes. Nothing is cached. The next request tries again. |
| The source has no such key | 404. Not cached, so each new request asks again, one at a time per key. |
| The owner is down | The caller loads the value itself, within limits. See [ADR 3](adr/0003-when-the-owner-does-not-answer.md). |
| A node joins | It gets about 1/N of the keys, with an empty cache, so those keys are loaded again. |
| A node leaves | Its keys go to all the others in small parts, and are loaded again. |
| Nodes have different lists | All requests are answered. A key can be loaded once per opinion about its owner. See [ADR 2](adr/0002-one-hop-and-two-sets-of-flights.md). |
| An invalidation overlaps a load | The loaded value is given to the callers who were waiting and then thrown away. |
| An invalidation cannot reach a node | 502 with the name of the node. The old value can live there until it expires. |
| A node restarts | It is empty and uses the list from its configuration until it gets a newer one. |

## Trade-offs

- **Availability over consistency.** Every running node answers every key, possibly with an old value. The age limit is the only promise that holds in all cases.
- **One owner, no replicas.** All memory holds different keys. The price is that a lost node means loading its share again.
- **HTTP between nodes.** Easy to inspect with curl; a binary protocol over one connection would be faster.
- **Waiting instead of serving old values.** When an entry expires, callers wait for the load. Serving the old value meanwhile would be faster but would break the age limit.

## Limits

- No failure detection and no agreement on the list of nodes. Something outside must send it.
- "One load" means one *at a time* while the list is stable, the owner is up, and the value fits in the cache. A value larger than the whole cache is loaded each time.
- The byte limits cover keys, values and an estimated 160 bytes per entry. Requests in progress and the runtime come on top.
- The limit on fallback loads relies on the source client stopping when it is cancelled.
- Someone who can choose keys can aim many of them at one node, because the hash is not secret.
- All nodes must run the same hash and the same number of virtual nodes. Changing either moves almost every key.
- On Linux the clock used for expiry stops while the machine is suspended, so a paused virtual machine can serve older values.
- No authentication or encryption. Anyone who can reach a node can change its list of nodes and make it call other addresses. Use on a trusted network only.

## At 100 times the scale

1. Membership from a gossip protocol or a small consensus service, with the version piggybacked on every request between nodes.
2. A new node asks the old owner before the source, so that growing the cluster does not load the source.
3. Two owners for the most popular keys, or a limit on load per node that passes the excess to the next node (consistent hashing with bounded loads).
4. Refresh popular entries shortly before they expire.
5. Several locks for the cache instead of one, and an eviction policy that a scan cannot empty.
6. A binary protocol that sends many keys in one request.
