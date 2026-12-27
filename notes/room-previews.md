# Room previews after restart

Desktop uses messages already in memory. A fresh login typically brings recent messages for every room. On resume, quiet rooms have no preview until the user opens them or a message arrives. `make desktop-pair` starts fresh each time. To test resume, close the app and run `dotnet run --project src/RSMatrix.Desktop -- --data-dir temp/desktop-data/pair`.

We tried requesting one timeline event per room in the initial state sync. Local Synapse returned previews without extra requests, but a reaction as the latest event left the preview blank. A higher limit increases work across all rooms and can still return only reactions. Filtering by event type cannot distinguish encrypted reactions from encrypted messages. The snapshot can also overlap with missed messages, which must be delivered in order after processing incoming room keys.

We kept the state-only request and explain the limitation in App settings → Rooms. Revisit previews if we introduce persistent timeline storage for other reasons.
