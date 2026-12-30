# Third-party notices

Dextromethorphan is built with open-source software. The dependency versions
listed here match `Directory.Packages.props` as of 2026-08-24. Package license
expressions are taken from the packages' NuGet metadata.

| Component | Version | License |
|---|---:|---|
| Microsoft.Data.Sqlite | 10.0.9 | MIT |
| Microsoft.Extensions.DependencyInjection | 10.0.0 | MIT |
| Microsoft.Extensions.Hosting | 10.0.0 | MIT |
| NAudio | 2.3.0 | MIT |
| BunLabs.NAudio.Flac | 2.0.1 | Microsoft Public License (MS-PL) |
| NAudio.Vorbis | 1.5.0 | MIT |
| Concentus.Oggfile | 1.0.7 | MIT |
| TagLibSharp | 2.3.0 | LGPL-2.1-only |
| SQLitePCLRaw.bundle_e_sqlite3 | 3.0.3 | Apache-2.0 |
| SoundTouch.Net | 2.3.2 | LGPL-2.1-or-later |
| Microsoft.ML.OnnxRuntime.Managed | 1.24.4 | MIT |
| Dextromethorphan.DstDecoder native decoder | repository version | Apache-2.0 |

This notice is informational and does not replace the license text supplied by
each upstream project. The native DST decoder's Apache 2.0 notice is retained
under `native/Dextromethorphan.DstDecoder/licenses`. NuGet packages and their
license metadata remain available through the normal package restore cache.

Word timing is optional, and the files it needs are not part of the app or this
repository. When the listener asks for them, the app downloads them from their
makers: the HTDemucs checkpoint (MIT), the LyricsAlignment-MTL checkpoint (MIT),
the native ONNX Runtime 1.24.4 (MIT), the CMU Pronouncing Dictionary (BSD
2-Clause) and the letter-to-sound weights of g2p_en (Apache-2.0).

The app itself carries the layout of the first two models, without their trained
weights, so that it can rebuild them from those checkpoints. The layouts derive
from Demucs, Copyright (c) Meta Platforms, Inc. and affiliates, and from
LyricsAlignment-MTL, Copyright (c) 2022 Jiawen Huang, both under the MIT License:

> Permission is hereby granted, free of charge, to any person obtaining a copy
> of this software and associated documentation files (the "Software"), to deal
> in the Software without restriction, including without limitation the rights
> to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
> copies of the Software, and to permit persons to whom the Software is
> furnished to do so, subject to the following conditions:
>
> The above copyright notice and this permission notice shall be included in all
> copies or substantial portions of the Software.
>
> THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
> IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
> FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
> AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
> LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
> OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
> SOFTWARE.
