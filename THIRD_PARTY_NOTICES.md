# Third-Party License Notices

VERGIL (`0.1.0-alpha`) distributes or bundles the third-party software components and fonts listed below. All copyright and license terms remain with their respective owners.

---

## 1. Distributed Component Inventory

### .NET / Native Runtime Components

| Component | Resolved Version | License |
| :--- | :--- | :--- |
| `.NET 10 Self-Contained Runtime` (`Microsoft.NETCore.App.Runtime.win-x64`) & `WindowsDesktop / WPF Runtime` (`Microsoft.WindowsDesktop.App.Runtime.win-x64`) | `.NET 10` (`net10.0-windows`, SDK `10.0.x`) | MIT License |
| `Microsoft.Web.WebView2` | `1.0.4370.26` | BSD-3-Clause (Microsoft WebView2 SDK `LICENSE.txt`) |
| `Microsoft.Data.Sqlite` & `Microsoft.Data.Sqlite.Core` | `10.0.0` | MIT License |
| `System.Diagnostics.EventLog` | `10.0.15` | MIT License |
| `System.Diagnostics.PerformanceCounter` | `10.0.15` | MIT License |
| `System.Management` | `10.0.2` | MIT License |
| `System.CodeDom` | `10.0.2` | MIT License |
| `SQLitePCLRaw.bundle_e_sqlite3`, `SQLitePCLRaw.core`, `SQLitePCLRaw.provider.e_sqlite3` | `2.1.11` | Apache License 2.0 |
| `SQLitePCLRaw.lib.e_sqlite3` (`e_sqlite3.dll`) | `2.1.14` | Apache License 2.0 (wrapper) / Public Domain (SQLite) |
| Microsoft Visual C++ Static Runtime (`/MT` linked into `Vergil.Launcher.exe`) | Visual Studio 2022 `v143` toolset | Microsoft Visual Studio License Terms (see Section 2) |

### Bundled Frontend Runtime Dependencies (`src/vergil-ui`, compiled into `wwwroot\`)

| Component | Resolved Version (`package-lock.json`) | License |
| :--- | :--- | :--- |
| `react` | `19.3.1` | MIT License |
| `react-dom` | `19.3.1` | MIT License |
| `scheduler` (transitive runtime dependency of `react-dom`) | `0.28.0` | MIT License |
| `lucide-react` | `0.511.0` | ISC License (portions from Feather under MIT License) |
| `@fontsource/inter` (bundled Inter font files) | `5.3.0` | SIL Open Font License 1.1 (OFL-1.1) |
| `@fontsource/jetbrains-mono` (bundled JetBrains Mono font files) | `5.3.0` | SIL Open Font License 1.1 (OFL-1.1) |

*(Build-time and test-only dependencies such as `vite`, `typescript`, `@vitejs/plugin-react`, `xunit`, and `Microsoft.NET.Test.Sdk` are not distributed in the compiled runtime package.)*

---

## 2. Redistribution & Licensing Verification Note (Visual C++ Static CRT)

`Vergil.Launcher.exe` is compiled with Microsoft Visual Studio 2022 (`v143`, `/MT` static C/C++ runtime linkage). Redistribution of Microsoft Visual C++ distributable code is governed by the **Microsoft Software License Terms for Microsoft Visual Studio** (including edition-specific eligibility terms such as Visual Studio Community vs. Professional/Enterprise organizational limits). Before any public or organizational distribution of compiled binaries, the project owner must confirm eligibility under the applicable Visual Studio license terms rather than assuming unrestricted redistribution rights.

---

## 3. Required License Texts & Copyright Notices

### Microsoft.Web.WebView2 (`1.0.4370.26`) — BSD-3-Clause

```text
Copyright (C) Microsoft Corporation. All rights reserved.

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are
met:

   * Redistributions of source code must retain the above copyright
notice, this list of conditions and the following disclaimer.
   * Redistributions in binary form must reproduce the above
copyright notice, this list of conditions and the following disclaimer
in the documentation and/or other materials provided with the
distribution.
   * The name of Microsoft Corporation, or the names of its contributors
may not be used to endorse or promote products derived from this
software without specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS
"AS IS" AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT
LIMITED TO, THE IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR
A PARTICULAR PURPOSE ARE DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT
OWNER OR CONTRIBUTORS BE LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL,
SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES (INCLUDING, BUT NOT
LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES; LOSS OF USE,
DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON ANY
THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT
(INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
```

---

### .NET Runtime, WPF, Microsoft.Data.Sqlite, System.*, React, React-DOM, Scheduler — MIT License

Applicable copyright holders:
- `.NET Foundation and Contributors` (`.NET 10 Runtime`, `WPF`, `Microsoft.Data.Sqlite`, `System.Diagnostics.EventLog`, `System.Diagnostics.PerformanceCounter`, `System.Management`, `System.CodeDom`)
- `Meta Platforms, Inc. and affiliates.` (`react`, `react-dom`, `scheduler`)
- `Cole Bemis 2013-2022` (Feather portions included in `lucide-react`)

```text
MIT License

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

---

### lucide-react (`0.511.0`) — ISC License

```text
ISC License

Copyright (c) for portions of Lucide are held by Cole Bemis 2013-2022 as part of Feather (MIT).
All other copyright (c) for Lucide are held by Lucide Contributors 2022.

Permission to use, copy, modify, and/or distribute this software for any
purpose with or without fee is hereby granted, provided that the above
copyright notice and this permission notice appear in all copies.

THE SOFTWARE IS PROVIDED "AS IS" AND THE AUTHOR DISCLAIMS ALL WARRANTIES
WITH REGARD TO THIS SOFTWARE INCLUDING ALL IMPLIED WARRANTIES OF
MERCHANTABILITY AND FITNESS. IN NO EVENT SHALL THE AUTHOR BE LIABLE FOR
ANY SPECIAL, DIRECT, INDIRECT, OR CONSEQUENTIAL DAMAGES OR ANY DAMAGES
WHATSOEVER RESULTING FROM LOSS OF USE, DATA OR PROFITS, WHETHER IN AN
ACTION OF CONTRACT, NEGLIGENCE OR OTHER TORTIOUS ACTION, ARISING OUT OF
OR IN CONNECTION WITH THE USE OR PERFORMANCE OF THIS SOFTWARE.
```

---

### SQLitePCLRaw (`2.1.11` / `2.1.14`) — Apache License 2.0 & SQLite (Public Domain)

- `SQLitePCLRaw` (`https://github.com/ericsink/SQLitePCL.raw`): Copyright Eric Sink / SourceGear, LLC. Licensed under the Apache License, Version 2.0 (`http://www.apache.org/licenses/LICENSE-2.0`). Distributed unmodified without warranty, on an "AS IS" BASIS, WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
- `SQLite` (`https://www.sqlite.org/copyright.html`): Dedicated to the Public Domain by its authors.

---

### Inter (`@fontsource/inter` `5.3.0`) & JetBrains Mono (`@fontsource/jetbrains-mono` `5.3.0`) — SIL Open Font License 1.1 (OFL-1.1)

- Inter Font Software: `Copyright 2016 The Inter Project Authors (https://github.com/rsms/inter)`
- JetBrains Mono Font Software: `Copyright 2020 The JetBrains Mono Project Authors (https://github.com/JetBrains/JetBrainsMono)`

```text
This Font Software is licensed under the SIL Open Font License, Version 1.1.
This license is copied below, and is also available with a FAQ at:
http://scripts.sil.org/OFL


-----------------------------------------------------------
SIL OPEN FONT LICENSE Version 1.1 - 26 February 2007
-----------------------------------------------------------

PREAMBLE
The goals of the Open Font License (OFL) are to stimulate worldwide
development of collaborative font projects, to support the font creation
efforts of academic and linguistic communities, and to provide a free and
open framework in which fonts may be shared and improved in partnership
with others.

The OFL allows the licensed fonts to be used, studied, modified and
redistributed freely as long as they are not sold by themselves. The
fonts, including any derivative works, can be bundled, embedded,
redistributed and/or sold with any software provided that any reserved
names are not used by derivative works. The fonts and derivatives,
however, cannot be released under any other type of license. The
requirement for fonts to remain under this license does not apply
to any document created using the fonts or their derivatives.

DEFINITIONS
"Font Software" refers to the set of files released by the Copyright
Holder(s) under this license and clearly marked as such. This may
include source files, build scripts and documentation.

"Reserved Font Name" refers to any names specified as such after the
copyright statement(s).

"Original Version" refers to the collection of Font Software components as
distributed by the Copyright Holder(s).

"Modified Version" refers to any derivative made by adding to, deleting,
or substituting -- in part or in whole -- any of the components of the
Original Version, by changing formats or by porting the Font Software to a
new environment.

"Author" refers to any designer, engineer, programmer, technical
writer or other person who contributed to the Font Software.

PERMISSION & CONDITIONS
Permission is hereby granted, free of charge, to any person obtaining
a copy of the Font Software, to use, study, copy, merge, embed, modify,
redistribute, and sell modified and unmodified copies of the Font
Software, subject to the following conditions:

1) Neither the Font Software nor any of its individual components,
in Original or Modified Versions, may be sold by itself.

2) Original or Modified Versions of the Font Software may be bundled,
redistributed and/or sold with any software, provided that each copy
contains the above copyright notice and this license. These can be
included either as stand-alone text files, human-readable headers or
in the appropriate machine-readable metadata fields within text or
binary files as long as those fields can be easily viewed by the user.

3) No Modified Version of the Font Software may use the Reserved Font
Name(s) unless explicit written permission is granted by the corresponding
Copyright Holder. This restriction only applies to the primary font name as
presented to the users.

4) The name(s) of the Copyright Holder(s) or the Author(s) of the Font
Software shall not be used to promote, endorse or advertise any
Modified Version, except to acknowledge the contribution(s) of the
Copyright Holder(s) and the Author(s) or with their explicit written
permission.

5) The Font Software, modified or unmodified, in part or in whole,
must be distributed entirely under this license, and must not be
distributed under any other license. The requirement for fonts to
remain under this license does not apply to any document created
using the Font Software.

TERMINATION
This license becomes null and void if any of the above conditions are
not met.

DISCLAIMER
THE FONT SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND,
EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO ANY WARRANTIES OF
MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT
OF COPYRIGHT, PATENT, TRADEMARK, OR OTHER RIGHT. IN NO EVENT SHALL THE
COPYRIGHT HOLDER BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY,
INCLUDING ANY GENERAL, SPECIAL, INDIRECT, INCIDENTAL, OR CONSEQUENTIAL
DAMAGES, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING
FROM, OUT OF OR IN CONNECTION WITH THE USE OR INABILITY TO USE THE FONT
SOFTWARE OR FROM OTHER DEALINGS IN THE FONT SOFTWARE.
```
