# Third-party notices

Clippy itself is under the licence in `LICENSE`. The files it ships with contain work of others too.

## MIT License

In `Clippy.exe` on Windows and `Clippy` on Linux:

- .NET: Copyright (c) .NET Foundation and Contributors. All rights reserved. The notices for what .NET
  itself contains are in `THIRD-PARTY-NOTICES-DOTNET.txt`.

In `Clippy.exe`:

- NAudio.Core and NAudio.Wasapi: © Mark Heath 2026
- Vortice.Direct3D11, Vortice.DirectX, Vortice.DXGI, Vortice.MediaFoundation and Vortice.Mathematics:
  Copyright (c) Amer Koleci and Contributors
- SharpGen.Runtime and SharpGen.Runtime.COM: (c) 2010-2017 Alexandre Mutel, 2017-2023 Jeremy
  Koritzinsky, 2023-2024 Amer Koleci

In `libclippy_linux.so`:

- the headers of PipeWire: Copyright © 2018 Wim Taymans
- the Rust standard library: Copyright (c) The Rust Project Developers (see
  https://thanks.rust-lang.org)

```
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

## NVIDIA Video Codec SDK

`clippy_nvenc.dll` and `libclippy_linux.so` are compiled with `nvEncodeAPI.h`, which carries this
notice:

```
This copyright notice applies to this header file only:

Copyright (c) 2010-2026 NVIDIA Corporation

Permission is hereby granted, free of charge, to any person
obtaining a copy of this software and associated documentation
files (the "Software"), to deal in the Software without
restriction, including without limitation the rights to use,
copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the software, and to permit persons to whom the
software is furnished to do so, subject to the following
conditions:

The above copyright notice and this permission notice shall be
included in all copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND,
EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES
OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND
NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT
HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY,
WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING
FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR
OTHER DEALINGS IN THE SOFTWARE.
```
