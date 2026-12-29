# Local homeserver notes

See [Testing](../../../README.md#testing) for the Make commands.
Requires Podman or Docker, Bash, curl, Python 3, and the .NET SDK.

- **Local testing only:** credentials are deliberately public. Do not expose the server beyond loopback or use it for real messages.
- `make matrix-up` starts three disposable homeservers: legacy Synapse on `http://127.0.0.1:8008`, OAuth 2.0 Synapse on `http://127.0.0.1:8009` backed by MAS (`http://127.0.0.1:8089`) and PostgreSQL, and Continuwuity on `http://127.0.0.1:8010`.
- `make matrix-up` seeds legacy Synapse and Continuwuity independently with sample rooms for Alice, Bob and Carol, a showcase workspace for Sam and his private chats as `sammy`. CI starts the servers directly with `matrix-test-server.sh up` and skips both seed scripts.
- Run `make desktop DESKTOP_USER=sam` for Synapse or `make desktop DESKTOP_USER=sam DESKTOP_SERVER=continuwuity` for Continuwuity. Both accounts are `@sam:localhost`, but each server has its own rooms and devices. Desktop keeps local data and recovery keys separate under `temp/desktop-data` and `temp/desktop-data-continuwuity`, respectively.
- Continuwuity runs without federation or OAuth. Register users with the token `rsmatrix-test-registration` (`m.login.registration_token`) and sign in with a password. Release images require a registration challenge. First-run mode is disabled so the first test user has ordinary permissions.
- `make desktop-pair` starts Alice and Bob on legacy Synapse in one window. Expand either account in the sidebar and select a room. Each run clears their local pair directory but keeps the recovery files used by the single-user shortcuts. To resume both devices, run `dotnet run --project src/RSMatrix.Desktop -- --data-dir temp/desktop-data/pair` instead.
- Like real deployments, an nginx proxy serves `8009`: password login, logout and refresh go to MAS, everything else to Synapse. So the OAuth server also accepts passwords.
- MAS has its admin API on, with a test client in `mas-config.yaml`. The OAuth tests create a fresh user through it for each run.
- All server state lives on tmpfs and is lost when stopped. Recreate with `make matrix-down` / `make matrix-up`, not a container restart, to reprovision users.
- Override `MATRIX_PORT`, `MATRIX_OAUTH_PORT`, `MATRIX_MAS_PORT`, `MATRIX_CONTINUWUITY_PORT`, `MATRIX_CONTAINER_NAME`, `MATRIX_SYNAPSE_IMAGE`, `MATRIX_CONTINUWUITY_IMAGE`, `MATRIX_MAS_IMAGE`, `MATRIX_POSTGRES_IMAGE`, `MATRIX_PROXY_IMAGE`, or `MATRIX_CONTAINER_RUNTIME` (`podman` or `docker`) as needed; keep the same environment for startup, tests, and cleanup.
- For non-OAuth tests, use `[Test, MatrixDataSource]`, take `HomeserverKind kind` and construct `new LocalHomeserver(kind)`. TUnit runs the test once per homeserver and includes the server name in the report. OAuth tests use only Synapse with MAS.
- Each test registers fresh users, independent of the Desktop sample accounts. Use `LocalHomeserver.RegisterClientAsync` for a syncing client or `RegisterUserAsync` for an HTTP session. Both return the username alongside the first device. Use `LoginClientAsync` for additional devices or to test login itself. `LocalHomeserver` keeps each user's recovery key for later devices.
- Set `RSMATRIX_TEST_LOG` to a log level like `Warning` or `Debug` to see the clients' logs.
- The interop tests with matrix-rust-sdk run `RustPeer` through `RSMATRIX_RUST_PEER`. `make test-integration` builds it with cargo, which fetches matrix-sdk 0.18 from crates.io into `~/.cargo` on the first build.
