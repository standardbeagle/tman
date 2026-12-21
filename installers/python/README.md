# tman (python wrapper)

Python/uv distribution of the [tman](https://github.com/standardbeagle/tman) native binary.

The package is `tman-runner` on PyPI (the name `tman` there belongs to another project); the command it installs is `tman`.

```sh
uv tool install tman-runner   # or: pipx install tman-runner
tman run --max-time 10m -- npm test
```

The native binary is downloaded from GitHub Releases on first run and cached under `~/.cache/tman`.
