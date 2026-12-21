# Third-Party Notices

Longe is licensed under the MIT License (see `LICENSE`). Certain source modules, runtime assets, and redistributed binary distributions (including the `Longe.Tool` CLI package and `longe-worker` archives) incorporate or adapt third-party open-source components under compatible permissive licenses (MIT, Apache-2.0, BSD-2-Clause, BSD-3-Clause, and SIL OFL-1.1). Their copyright notices and license terms are reproduced below.

---

## 1. `Longe.Fs.Patch` — OpenAI Codex & deepseek-harness (`MIT AND Apache-2.0`)

`src/Longe.Fs.Patch` (`Longe.Fs.Patch.dll`) is a C# port of the `dsh-fs-patch` package from `deepseek-harness` (`fcc0ad46`, `packages/fs/fs-patch`), which adapts patch parsing and text update logic from OpenAI Codex `rust-v0.158.0` (`codex-rs/apply-patch/src/parser.rs`, `streaming_parser.rs`, `seek_sequence.rs`, `file_update.rs`, and `text_file.rs`). Modifications in Longe translate the TypeScript API into C# records and structured exceptions while preserving behavior, diagnostics, and line locations.

### OpenAI Codex (`Apache-2.0`)

Copyright 2025 OpenAI. Licensed under the Apache License, Version 2.0 (full text in Appendix A below).

### deepseek-harness (`MIT`)

```text
MIT License

Copyright (c) 2026 DeepSeek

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

## 2. Web Frontend & Plugin Client SDK — deepseek-harness (`MIT`)

Browser frontend packages under `web/` and the client plugin build preset under `sdk/plugin/client/` originate from [deepseek-harness](https://github.com/deepseek-ai/deepseek-harness) (baseline `5badb15009ae1756c3afe0ae0cef1faafc290ccc`, `dsh-v0.2.1-alpha.1`), maintained independently by Longe Contributors under the MIT License:

```text
MIT License

Copyright (c) 2026 DeepSeek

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

## 3. Cordis / Shigma Browser Runtime Packages (`MIT`)

`web/vendor/{cordis,cosmokit,group,include,loader,schemastery,timer}` and `web/packages/boot/hmr` incorporate code from Cordis and related libraries:

```text
MIT License

Copyright (c) 2021-present Shigma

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

## 4. `Longe.Llm.Providers` Behavioral Port — `pi-ai` (`MIT`)

Portions of `src/Longe.Llm.Providers` (`ThinkingFormatDispatch.cs`, `AnthropicThinkingTiers.cs`, `AnthropicMessagesWire.cs`, `ChatCompletionsWire.cs`) port wire-protocol behavior from `pi-ai` ([earendil-works/pi](https://github.com/earendil-works/pi), `0.85.1`):

```text
MIT License

Copyright (c) 2025 Mario Zechner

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

## 5. Usage Provider Contract References & Theme Assets

- **CodexBar** (https://github.com/steipete/CodexBar, commit `0741047cb7a21b005b7b6509d83df022fe1291d2`): Copyright (c) 2026 Peter Steinberger, MIT License (API contract reference for `Longe.Usage.Providers`).
- **AIUsage** (https://github.com/sylearn/AIUsage, commit `5549e2da7c5372d7c33335e150ed7a487e8bdc3`): Copyright 2026 AIUsage contributors, Apache License 2.0 (architecture and contract reference for `Longe.Usage.Providers`; full Apache-2.0 text in Appendix A).
- **node-addon-landlock-run** (`web/native/system/packages/*`): Copyright (c) 2026 node-addon-landlock-run contributors, BSD-3-Clause License.
- **Theme Palettes & Fonts** (`web/packages/longe/client-ui-themes`, `web/packages/longe/client-ui-brand`):
  - Primer Primitives high-contrast palettes — Copyright (c) GitHub, Inc., MIT License.
  - Solarized — Copyright (c) 2011 Ethan Schoonover, MIT License.
  - Catppuccin — Copyright (c) 2021 Catppuccin, MIT License.
  - Fusion Pixel Font, Jacquard, and GNU Unifont — SIL Open Font License 1.1 (font license texts distributed alongside the font files).
- **Phosphor Icons** (https://github.com/phosphor-icons/core, duotone weight, set version 2.1.1): Copyright (c) 2023 Phosphor Icons, MIT License. The expedition mode icon table (`web/packages/longe/client-expedition/src/client/icon-paths.ts`) embeds path data from this set; full MIT text in `web/THIRD_PARTY_NOTICES.md`.

---

## 6. Redistributed .NET Runtime & NuGet SDK Libraries

Self-contained binary distributions (such as `longe-worker-<version>-<rid>.tar.gz`) bundle the .NET Runtime, ASP.NET Core Shared Framework, and third-party NuGet libraries pinned in `Directory.Packages.props`:

| Component / Package | License | Copyright / Notice |
|---|---|---|
| .NET Runtime, ASP.NET Core, `Microsoft.Extensions.*`, `Microsoft.Data.Sqlite`, `Microsoft.CodeAnalysis.*`, `System.ClientModel` | MIT | Copyright (c) .NET Foundation and Contributors |
| `NuGet.Protocol`, `NuGet.Packaging` | Apache-2.0 | Copyright (c) .NET Foundation and Contributors |
| `OpenAI` (.NET SDK) | MIT | Copyright (c) OpenAI |
| `YamlDotNet` | MIT | Copyright (c) Antoine Aubry and contributors |
| `Markdig` | BSD-2-Clause | Copyright (c) Alexandre Mutel |
| `NodaTime` | Apache-2.0 | Copyright (c) The Noda Time Authors |
| `Wasmtime` (.NET bindings & runtime) | Apache-2.0 WITH LLVM-exception | Copyright (c) Bytecode Alliance |
| `SixLabors.ImageSharp` (3.1.11) | Apache-2.0 | Copyright (c) Six Labors |
| `ZstdSharp.Port` | MIT | Copyright (c) Oleg Stepanischev |
| `BouncyCastle.Cryptography`, `Portable.BouncyCastle` | MIT | Copyright (c) The Legion of the Bouncy Castle Inc. |
| `Newtonsoft.Json` | MIT | Copyright (c) James Newton-King |
| `lunar-csharp` (1.6.8) | MIT | Copyright (c) 2022 6tail |
| `NBitcoin`, `Nethereum.*`, `Konscious.Security.Cryptography.Argon2`, `NetVips`, `PhotinoX` | MIT | Respective copyright holders under the MIT License |

---

## Appendix A: Apache License, Version 2.0

```text
                                 Apache License
                           Version 2.0, January 2004
                        http://www.apache.org/licenses/

TERMS AND CONDITIONS FOR USE, REPRODUCTION, AND DISTRIBUTION

1.  Definitions.

    "License" shall mean the terms and conditions for use, reproduction,
    and distribution as defined by Sections 1 through 9 of this document.

    "Licensor" shall mean the copyright owner or entity authorized by
    the copyright owner that is granting the License.

    "Legal Entity" shall mean the union of the acting entity and all
    other entities that control, are controlled by, or are under common
    control with that entity. For the purposes of this definition,
    "control" means (i) the power, direct or indirect, to cause the
    direction or management of such entity, whether by contract or
    otherwise, or (ii) ownership of fifty percent (50%) or more of the
    outstanding shares, or (iii) beneficial ownership of such entity.

    "You" (or "Your") shall mean an individual or Legal Entity
    exercising permissions granted by this License.

    "Source" form shall mean the preferred form for making modifications,
    including but not limited to software source code, documentation
    source, and configuration files.

    "Object" form shall mean any form resulting from mechanical
    transformation or translation of a Source form, including but
    not limited to compiled object code, generated documentation,
    and conversions to other media types.

    "Work" shall mean the work of authorship, whether in Source or
    Object form, made available under the License, as indicated by a
    copyright notice that is included in or attached to the work
    (an example is provided in the Appendix below).

    "Derivative Works" shall mean any work, whether in Source or Object
    form, that is based on (or derived from) the Work and for which the
    editorial revisions, annotations, elaborations, or other modifications
    represent, as a whole, an original work of authorship. For the purposes
    of this License, Derivative Works shall not include works that remain
    separable from, or merely link (or bind by name) to the interfaces of,
    the Work and Derivative Works thereof.

    "Contribution" shall mean any work of authorship, including
    the original version of the Work and any modifications or additions
    to that Work or Derivative Works thereof, that is intentionally
    submitted to Licensor for inclusion in the Work by the copyright owner
    or by an individual or Legal Entity authorized to submit on behalf of
    the copyright owner. For the purposes of this definition, "submitted"
    means any form of electronic, verbal, or written communication sent
    to the Licensor or its representatives, including but not limited to
    communication on electronic mailing lists, source code control systems,
    and issue tracking systems that are managed by, or on behalf of, the
    Licensor for the purpose of discussing and improving the Work, but
    excluding communication that is conspicuously marked or otherwise
    designated in writing by the copyright owner as "Not a Contribution."

    "Contributor" shall mean Licensor and any individual or Legal Entity
    on behalf of whom a Contribution has been received by Licensor and
    subsequently incorporated within the Work.

2.  Grant of Copyright License. Subject to the terms and conditions of
    this License, each Contributor hereby grants to You a perpetual,
    worldwide, non-exclusive, no-charge, royalty-free, irrevocable
    copyright license to reproduce, prepare Derivative Works of,
    publicly display, publicly perform, sublicense, and distribute the
    Work and such Derivative Works in Source or Object form.

3.  Grant of Patent License. Subject to the terms and conditions of
    this License, each Contributor hereby grants to You a perpetual,
    worldwide, non-exclusive, no-charge, royalty-free, irrevocable
    (except as stated in this section) patent license to make, have made,
    use, offer to sell, sell, import, and otherwise transfer the Work,
    where such license applies only to those patent claims licensable
    by such Contributor that are necessarily infringed by their
    Contribution(s) alone or by combination of their Contribution(s)
    with the Work to which such Contribution(s) was submitted. If You
    institute patent litigation against any entity (including a
    cross-claim or counterclaim in a lawsuit) alleging that the Work
    or a Contribution incorporated within the Work constitutes direct
    or contributory patent infringement, then any patent licenses
    granted to You under this License for that Work shall terminate
    as of the date such litigation is filed.

4.  Redistribution. You may reproduce and distribute copies of the
    Work or Derivative Works thereof in any medium, with or without
    modifications, and in Source or Object form, provided that You
    meet the following conditions:

    (a) You must give any other recipients of the Work or
    Derivative Works a copy of this License; and

    (b) You must cause any modified files to carry prominent notices
    stating that You changed the files; and

    (c) You must retain, in the Source form of any Derivative Works
    that You distribute, all copyright, patent, trademark, and
    attribution notices from the Source form of the Work,
    excluding those notices that do not pertain to any part of
    the Derivative Works; and

    (d) If the Work includes a "NOTICE" text file as part of its
    distribution, then any Derivative Works that You distribute must
    include a readable copy of the attribution notices contained
    within such NOTICE file, excluding those notices that do not
    pertain to any part of the Derivative Works, in at least one
    of the following places: within a NOTICE text file distributed
    as part of the Derivative Works; within the Source form or
    documentation, if provided along with the Derivative Works; or,
    within a display generated by the Derivative Works, if and
    wherever such third-party notices normally appear. The contents
    of the NOTICE file are for informational purposes only and
    do not modify the License. You may add Your own attribution
    notices within Derivative Works that You distribute, alongside
    or as an addendum to the NOTICE text from the Work, provided
    that such additional attribution notices cannot be construed
    as modifying the License.

    You may add Your own copyright statement to Your modifications and
    may provide additional or different license terms and conditions
    for use, reproduction, or distribution of Your modifications, or
    for any such Derivative Works as a whole, provided Your use,
    reproduction, and distribution of the Work otherwise complies with
    the conditions stated in this License.

5.  Submission of Contributions. Unless You explicitly state otherwise,
    any Contribution intentionally submitted for inclusion in the Work
    by You to the Licensor shall be under the terms and conditions of
    this License, without any additional terms or conditions.
    Notwithstanding the above, nothing herein shall supersede or modify
    the terms of any separate license agreement you may have executed
    with Licensor regarding such Contributions.

6.  Trademarks. This License does not grant permission to use the trade
    names, trademarks, service marks, or product names of the Licensor,
    except as required for reasonable and customary use in describing the
    origin of the Work and reproducing the content of the NOTICE file.

7.  Disclaimer of Warranty. Unless required by applicable law or
    agreed to in writing, Licensor provides the Work (and each
    Contributor provides its Contributions) on an "AS IS" BASIS,
    WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or
    implied, including, without limitation, any warranties or conditions
    of TITLE, NON-INFRINGEMENT, MERCHANTABILITY, or FITNESS FOR A
    PARTICULAR PURPOSE. You are solely responsible for determining the
    appropriateness of using or redistributing the Work and assume any
    risks associated with Your exercise of permissions under this License.

8.  Limitation of Liability. In no event and under no legal theory,
    whether in tort (including negligence), contract, or otherwise,
    unless required by applicable law (such as deliberate and grossly
    negligent acts) or agreed to in writing, shall any Contributor be
    liable to You for damages, including any direct, indirect, special,
    incidental, or consequential damages of any character arising as a
    result of this License or out of the use or inability to use the
    Work (including but not limited to damages for loss of goodwill,
    work stoppage, computer failure or malfunction, or any and all
    other commercial damages or losses), even if such Contributor
    has been advised of the possibility of such damages.

9.  Accepting Warranty or Additional Liability. While redistributing
    the Work or Derivative Works thereof, You may choose to offer,
    and charge a fee for, acceptance of support, warranty, indemnity,
    or other liability obligations and/or rights consistent with this
    License. However, in accepting such obligations, You may act only
    on Your own behalf and on Your sole responsibility, not on behalf
    of any other Contributor, and only if You agree to indemnify,
    defend, and hold each Contributor harmless for any liability
    incurred by, or claims asserted against, such Contributor by reason
    of your accepting any such warranty or additional liability.

END OF TERMS AND CONDITIONS
```
