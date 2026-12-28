# Release channels

| Branch | Channel | Tag example | Publication |
| --- | --- | --- | --- |
| `master` | stable | `v1.12.0.0` | GitHub Releases |
| `beta` | beta | `v1.12.0.1-beta.1` | GitHub Releases |
| `test` | test | `v1.12.0.2-test.1` | Local only |
| `dev` | development | None | None |

Ordinary branch pushes do not publish packages. Stable and beta use the public release workflow after a valid tag push or a manual run. Start a manual run from `master` or `beta` and supply the full tag. Publication creates a missing public Git tag after its builds pass. Stable becomes GitHub `latest`. Beta is a prerelease.

Every build uses the current head of its channel branch. Its artifacts and manifest share the numeric version and source commit. A stable version ends in `.0`. Increase the fourth field for a development or test version. Increase the third field and reset the fourth to zero for a stable release. Do not reuse a numeric version across channels.

## Local test builds

Build the isolated test application locally and install the package directly on the target device.
The Test channel ignores saved feed addresses and never falls back to Stable or Beta.
Only Stable and Beta are published by GitHub Actions.
