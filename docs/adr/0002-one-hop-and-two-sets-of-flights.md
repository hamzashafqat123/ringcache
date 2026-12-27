# 2. One hop, and loads never wait for another node

**Context.** Nodes learn about membership changes at slightly different moments, and a message to one of them can get lost. For a while node A can think B owns a key while B thinks A does. If each passes the request on, it can go round for ever.

There is a less obvious form of the same problem. Each node shares work between callers who want the same key. If A's callers wait for B, B's callers wait for A, and a request from a peer may join either group, both nodes wait for each other until a timeout.

**Decision.**
- A request between nodes uses its own route, `/peer/{key}`. The node that receives it answers it, by loading if it has to, even if it thinks the key belongs elsewhere.
- A node keeps two separate sets of shared work: *loads* (reading the source) and *fetches* (asking the owner). A fetch may wait for a load. A load never waits for anything but the source.

**Alternatives.**
- *Agree on membership first*, with a consensus service such as etcd. This removes most of the disagreement but adds a system to run, and a node can still act on the old list for a moment.
- *Refuse a request for a key the node does not own.* Clean, but the caller then has to load the value itself or try again, at the moment when the cluster is already busy.

**Consequences.**
- Nodes that disagree still answer. The cost is one extra load per different opinion about the owner. The "one load" guarantee needs a stable list.
- A value loaded for a key the node does not own goes into the small cache with a short life.
- Nothing repairs a node that missed a list. `/status` shows the version each node has, and whoever changes the cluster should send the list again until every node has it.
