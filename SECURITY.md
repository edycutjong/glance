# Security policy

GLANCE is an offline, single-machine game: it opens no network sockets (see `scripts/verify_offline.sh` and `bench/` for the measured check) and stores only local run results.

## Reporting a vulnerability
Use GitHub's private vulnerability reporting (Security tab → *Report a vulnerability*) on this repository. Please do not open a public issue for a security problem. I aim to reply within 7 days.

## Scope
The game code in `src/`, the scripts in `scripts/`, and the CI workflows in `.github/`. Third-party fonts and the Godot engine are out of scope; report those upstream.

## Automated checks
`security.yml` runs gitleaks over the full history and a NuGet vulnerability audit; `codeql.yml` runs CodeQL for C#; Dependabot watches NuGet and GitHub Actions.
