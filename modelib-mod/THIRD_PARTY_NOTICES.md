# Third-Party Notices (Modelib.SpireNet)

`Modelib.SpireNet` is a standalone Modelib adapter plugin & model package built on top of SpireNet and Modelib.

## 1. Modelib (`runner/modelib_client.py`)

- Upstream: https://github.com/iRyougi/Modelib
- Upstream source: `python/modelib_client.py` (commit `6d7a693`, blob `3a9c2ab`)
- Included verbatim as `runner/modelib_client.py` (pure-stdlib TCP client for the `modelib/1` protocol).
- `adapter/SpireNetAdapter.csproj` compiles against `Modelib.dll` (`IObservationAdapter` / `IObservationEncoder` public plugin interface) as a compile-time reference (`<Private>false</Private>`); `Modelib.dll` is never copied or redistributed.
- License: MIT

```text
MIT License

Copyright (c) 2026 iRyougi and contributors

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## 2. SpireNet (`../../mod/HostSrc/`, `../../server/spire/`, `../../vocab/`)

- Upstream: https://github.com/YuuLuo/spirenet
- License: MIT
- Compiled directly from this repository's shared fair-play encoder (`mod/HostSrc/`, Calc4) and pure-Python inference modules (`server/spire/`).
