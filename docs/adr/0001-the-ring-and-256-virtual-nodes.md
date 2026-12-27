# 1. A hash ring with 256 virtual nodes and our own stable hash

**Context.** Every node must name the same owner for a key without asking anyone. When a node joins or leaves, most keys should stay where they are. With `hash % N`, going from 3 to 4 nodes moves three quarters of the keys.

**Decision.** Each node gets 256 points on a circle of 2^64 positions. A key belongs to the first point at or after its own position.

*The hash* is FNV-1a (64 bit) over UTF-8, followed by the 64-bit finalizer of MurmurHash3. It is about 20 lines, has published test values and gives the same result on every machine. `string.GetHashCode` is seeded differently in each .NET process, so two nodes would disagree about everything.

*The number of points* is a constant and not a setting, because two nodes with different numbers would disagree about owners. The table shows the load of the busiest node, where 1.00x is a perfectly equal share, over 200 clusters with random names. The shares are exact arc lengths. To repeat it: `dotnet run --project src/RingCache.Demo -c Release -- balance`.

| Virtual nodes | 3 nodes: median / worst | 10 nodes: median / worst | Building the ring, 10 nodes |
|---|---|---|---|
| 1 | 1.86x / 2.89x | 2.85x / 6.08x | 0.11 ms |
| 16 | 1.20x / 1.64x | 1.39x / 2.02x | 0.88 ms |
| 64 | 1.11x / 1.30x | 1.20x / 1.49x | 1.67 ms |
| 128 | 1.07x / 1.21x | 1.14x / 1.30x | 1.95 ms |
| **256** | **1.05x / 1.18x** | **1.09x / 1.24x** | **3.98 ms** |
| 512 | 1.03x / 1.12x | 1.07x / 1.14x | 8.74 ms |
| 1024 | 1.03x / 1.09x | 1.05x / 1.11x | 26.25 ms |

With 256, the busiest of 10 nodes typically has 9% more than its share. Doubling the number gains two points and doubles the build time. Finding an owner took between 0.2 and 0.4 microseconds for 16 points and more, with no clear trend, on a laptop that was also doing other work. The timings are rough; the shares are exact.

**Alternatives.**
- *Rendezvous hashing* (score every node for each key, take the highest). Very even and needs no table, but each lookup looks at every node.
- *Jump hash.* No memory and very even, but only the last node in the list can leave.
- *A fixed number of slots*, as in Redis Cluster. Gives control over which slot goes where, but the assignment must be stored and agreed on.

**Consequences.**
- One change moves about 1/N of the keys, and only to or from that node. When a node leaves, its keys are spread over all the others.
- The balance concerns keys, not requests. One very popular key still has one owner; the hot cache is there for that.
- Changing the hash or the constant later moves almost every key, so it needs a planned cold start.
- The hash is not secret. Someone who can choose keys can aim them at one node.
