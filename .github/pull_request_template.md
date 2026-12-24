## What changed and why

## How it was checked
- [ ] `dotnet build glance.sln -warnaserror`
- [ ] `dotnet test glance.sln`
- [ ] `scripts/loop.sh 3` (if gameplay, timing or scoring changed)
- [ ] No GRID data, derived data, secrets or `.env` files staged
- [ ] Any number in docs or the README matches a file in `bench/`
