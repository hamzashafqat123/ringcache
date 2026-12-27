# 3. When the owner does not answer

**Context.** A dead owner must not make its keys unavailable. But the obvious answer, "then load it yourself", is how a small failure becomes a large one: every node sends its misses to the source at once.

**Decision.** The caller separates two cases.

| What the caller sees | What it does |
|---|---|
| The owner answers "the load failed" | Pass the error on. The source was just asked and failed. |
| No connection, a timeout, or an answer that is not from RingCache | Load the value here. |

Loading it here is limited in four ways:
1. Callers on one node still share one load per key, so a key is loaded at most once at a time per running node.
2. At most 8 such loads run at once on a node (`MaxFallbackLoads`). The rest queue, and give up when the load timeout ends.
3. The value is kept for 5 seconds at most (`FallbackTtl`), so it does not push out the node's own keys for long.
4. After a failure the node does not ask that owner again for 2 seconds (`PeerCooldown`), so a dead owner does not slow down every request.

The time limit for asking the owner must be longer than the time limit for a load. Otherwise a slow load would look like a dead owner and cause a second load. The node refuses to start if it is not.

**Alternatives.**
- *Treat every error as "owner down"*, which is what groupcache does. When the source fails, every node then tries it once more, which is the worst moment for it.
- *Ask the next node on the ring.* This keeps one load per key while the owner is down. But the node that receives the extra keys also has to handle their traffic, and it needs a rule for when that one is down too.
- *A separate pool of spare nodes* (Facebook's Gutter). It protects the others from that extra traffic, but needs idle machines. The short life here is the same idea without them.

**Consequences.**
- With an owner down and still in the list, a key can be loaded once per running node every 5 seconds. Removing the dead node from the list brings back one load per key.
- A short network fault leads to extra loads for up to 2 seconds after it ends.
- A request can take up to the peer timeout plus the load timeout.
