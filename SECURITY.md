# Security policy

GLANCE is an offline, single-machine game: `src/` contains no network code, and it stores only local run results. The offline check (`scripts/verify_offline.sh`, output in `bench/offline-proof.txt`) was measured on one Mac by socket sampling and a network-denying sandbox; Linux and Windows were not measured.

## Reporting a vulnerability
Use GitHub's private vulnerability reporting (Security tab → *Report a vulnerability*) on this repository. Please do not open a public issue for a security problem. I aim to reply within a week. (Private vulnerability reporting must be enabled in the repository settings; the repository is private until submission.)

## Scope
The game code in `src/`, the scripts in `scripts/`, and the CI workflows in `.github/`. Third-party fonts and the Godot engine are out of scope; report those upstream.

## Automated checks
CI stage 2 (`ci.yml`) runs gitleaks over the full history and a NuGet vulnerability audit; `codeql.yml` runs CodeQL on the C#, Python, JavaScript and workflow files; Dependabot watches NuGet and GitHub Actions.
