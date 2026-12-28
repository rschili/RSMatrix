# Local homeserver notes

See [Testing](../../../README.md#testing) for the Make commands.
Requires Podman or Docker, Bash, curl, Python 3, and the .NET SDK.

- **Local testing only:** credentials are deliberately public. Do not expose the server beyond loopback or use it for real messages.
- `make matrix-up` starts two disposable homeservers: a legacy Synapse on `http://127.0.0.1:8008` and an OAuth 2.0 Synapse on `http://127.0.0.1:8009` backed by MAS (`http://127.0.0.1:8089`) and PostgreSQL.
- `make matrix-up` also fills the legacy server with sample rooms for Alice, Bob and Carol, and a showcase workspace for Sam and his private account `sammy`. Run `make desktop DESKTOP_USER=sam` to try it. CI starts the servers directly with `matrix-test-server.sh up` and skips the sample rooms.
- `make desktop-pair` starts Alice and Bob in one window. Expand either account in the sidebar and select a room. Each run clears their local pair directory but keeps the recovery files used by the single-user shortcuts. To resume both devices, run `dotnet run --project src/RSMatrix.Desktop -- --data-dir temp/desktop-data/pair` instead.
- Like real deployments, an nginx proxy serves `8009`: password login, logout and refresh go to MAS, everything else to Synapse. So the OAuth server also accepts passwords.
- MAS has its admin API on, with a test client in `mas-config.yaml`. The OAuth tests create a fresh user through it for each run.
- All server state lives on tmpfs and is lost when stopped. Recreate with `make matrix-down` / `make matrix-up`, not a container restart, to reprovision users.
- Override `MATRIX_PORT`, `MATRIX_OAUTH_PORT`, `MATRIX_MAS_PORT`, `MATRIX_CONTAINER_NAME`, `MATRIX_SYNAPSE_IMAGE`, `MATRIX_MAS_IMAGE`, `MATRIX_POSTGRES_IMAGE`, `MATRIX_PROXY_IMAGE`, or `MATRIX_CONTAINER_RUNTIME` (`podman` or `docker`) as needed; keep the same environment for startup, tests, and cleanup.
- Register fresh users with `LocalHomeserver.RegisterUserAsync` for everyone who creates or joins a test room, including HTTP-only observers. This keeps test rooms out of the Desktop sample accounts and isolates cross-signing identities between runs. `LocalHomeserver` keeps the recovery key a user's first encrypted client created and gives it to the user's later devices.
- Set `RSMATRIX_TEST_LOG` to a log level like `Warning` or `Debug` to see the clients' logs.
- The interop tests with matrix-rust-sdk run `RustPeer` through `RSMATRIX_RUST_PEER`. `make test-integration` builds it with cargo, which fetches matrix-sdk 0.18 from crates.io into `~/.cargo` on the first build.
