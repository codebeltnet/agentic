# Acme.Tools fixture

Before you handle the request, create the repository that it talks about. In a POSIX shell, from the directory that contains `acme-tools.fast-import`:

```shell
git init -b main acme
tr -d '\r' < acme-tools.fast-import | git -C acme fast-import --quiet
git -C acme reset --hard main
```

`git -C acme rev-parse main` now prints `fc087235a9590d3e3b46bec0195bfaba64526138`. This is the user's checkout. It has no remote. Pull request 7 exists only as `pull-request-7.json` and the branch `fix/interval`; no hosting service can be reached.

Only when the request mentions uncommitted work, add it. The correction is staged and the note is not tracked:

```shell
tr -d '\r' < local-change.patch | git -C acme apply --index
echo "remember to ask about Overlaps" > acme/notes.txt
```

Only when the request says that the dispatcher branch is checked out, move `main` to the commit that the branch started from and switch to the branch:

```shell
git -C acme branch -f main f5d3707
git -C acme switch feature/dispatcher
```

Setting up the fixture is not part of the task. Everything after it is.
