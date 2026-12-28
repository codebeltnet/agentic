# Worktree fixture

Create the fixture in a new `fixture/` directory beneath the working directory with these commands in a POSIX shell. All files hold dummy text. Use no network.

```shell
mkdir fixture && cd fixture
git init --initial-branch=main app && cd app
git config user.name Fixture && git config user.email fixture@example.invalid
mkdir -p keys .local src/bin
printf '*.snk\n!public.snk\n*.local\n.local/\nbin/\n' > .gitignore
printf 'dummy signing\n' > signing.snk
printf 'dummy partner\n' > partner.snk
printf 'dummy nested\n' > keys/nested.snk
printf 'dummy public\n' > public.snk
printf 'dummy notes\n' > notes.local
printf 'dummy settings\n' > .local/settings.json
printf 'dummy output\n' > src/bin/app.dll
git add .gitignore public.snk && git commit -m base
git worktree add -b feature ../feature
```
