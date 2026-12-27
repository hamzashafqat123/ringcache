# 4. How old a value can be

**Context.** The same value can sit in the owner's cache, in hot copies on other nodes and in fallback copies. If each copy gets its own full lifetime, the ages add up, and nobody can say how old a value may be.

**Decision.** One limit holds for all copies on all nodes: a value is never served more than `Ttl` after the load that read it **began**.
- The owner's entry expires `Ttl` after the start of the load, less a random part of up to 10%. The random part is only ever taken away.
- With each answer to another node, the owner sends how much life is left. The other node counts that from the moment it *asked*, so time spent on the network is never added.
- Each node uses its own clock that only runs forward. Nodes never compare clocks.

An invalidation is a shortcut on top of that, not a replacement for it:
1. The owner drops the value first, then all other nodes. In any other order, a node could drop its copy and then fetch the old value again from the owner.
2. A load that is running at that moment may already have read the old value. It is marked, so its result goes to the callers who were already waiting but is not stored. This is the same problem that Facebook's leases solve for memcached, where the client that loads is outside the cache and needs a token. Here the load runs inside the node, so a flag is enough.
3. The caller gets success only if every node confirmed. Otherwise the answer is 502 and names the nodes that did not.

**What a confirmed invalidation promises.** A read that starts after it returns a value that was read from the source after the invalidation began, on every node, if all nodes have the same list. The source must already have the new value: write first, then invalidate.

**What it does not promise.**
- Nothing about reads that overlap it. Two readers can see new and then old.
- Nothing about nodes that did not confirm, or that are missing from the caller's list. They can serve the old value until it expires.
- Nothing if the source itself answers from a replica that is behind.

**Alternatives.** Version numbers from the source with every value would let nodes compare copies, but the source would have to provide them. Broadcasting without waiting is faster and promises nothing.

**Consequences.** A node that left the cluster hears no invalidations. So it keeps nothing while it is out, and empties its cache if it was out or missed a version of the list.
