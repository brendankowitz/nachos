# Third-party notices

This file records the scoped DacFx, SqlClient SNI runtime and SQL Server Types
entries below. It is not a complete inventory of Nachos dependencies. Release
producers must supply all other required third-party notices and license texts.

## Microsoft.SqlServer.DacFx 170.4.83

Publisher: Microsoft. This component is governed by **Microsoft Software License
Terms, Microsoft SQL Server Data-Tier Application Framework**, not the Nachos
MIT license.

The complete, unmodified [license text](eng/licenses/Microsoft.SqlServer.DacFx/170.4.83/license.txt)
accompanies this notice. The [published package license](https://www.nuget.org/packages/Microsoft.SqlServer.DacFx/170.4.83/License)
is another source. The license text, including its regional provisions, controls;
this notice is not a substitute for it.

The [repository owner's approval](https://github.com/brendankowitz/nachos/issues/2#issuecomment-6048060868)
is an engineering-policy exception for this exact package version in the Nachos
API and CLI. That approval itself does not cover other versions, packages or
unrelated artifacts. The separate
[Microsoft-primary policy decision](https://github.com/brendankowitz/nachos/pull/6#issuecomment-6083936795)
supports the other exact records below; it does not expand this DacFx record.
Any version change requires fresh technical identity and complete license-text
review and authorization.

### Redistribution conditions and release obligations

Section 3 identifies the software as Distributable Code and permits distribution
in applications you develop, subject to its conditions. In particular:

- Section 3(b)(i) requires significant primary functionality in the application.
- Section 3(b)(ii) requires distributors and external end users to agree to terms
  protecting the Distributable Code and Microsoft at least as much as the
  Microsoft agreement.
- Section 3(b)(iii) requires indemnifying, defending, and holding Microsoft
  harmless from claims, including attorneys' fees, related to distribution or
  use of the application, except to the extent a claim is based solely on the
  unmodified Distributable Code.
- Section 3(c) restricts misleading use of Microsoft's trademarks/trade dress
  and source-code modification or distribution that would subject the covered
  code or Microsoft intellectual property to the source-disclosure or
  modification-rights licenses described there.

The license's remaining conditions, including notice-preservation and export
restrictions, also apply. The release owner must address the required downstream
terms, agreement/assent process, and indemnification obligations before
redistribution. No such process or compliance determination is implemented by
this notice or the license checker.

Copying these files or passing an engineering audit does not constitute EULA
acceptance, evidence of downstream assent, a waiver, or certification of legal
compliance.

## Microsoft.Data.SqlClient.SNI.runtime 6.0.3

Publisher: Microsoft. This component is governed by **Microsoft Software
License Terms, MICROSOFT.DATA.SQLCLIENT.SNI LIBRARY**, not the Nachos MIT license.
The complete, unchanged [LICENSE.txt](eng/licenses/Microsoft.Data.SqlClient.SNI.runtime/6.0.3/LICENSE.txt)
accompanies this notice. The [exact-version package license](https://www.nuget.org/packages/Microsoft.Data.SqlClient.SNI.runtime/6.0.3/License)
is another source; the complete vendor terms control, not this summary.

The [owner's Microsoft-primary acceptance](https://github.com/brendankowitz/nachos/pull/6#issuecomment-6083936795)
is engineering policy for reviewed exact identities and primary terms. It is
not a new publisher grant, EULA assent or evidence of redistribution compliance.

SNI's separate Distributable Code conditions remain applicable, including use
within applications rather than standalone distribution, protective terms for
distributors and external end users, and indemnification with the document's
stated exception. Data/consent duties, export restrictions, and retention of
Microsoft and supplier notices also remain release-owner obligations.
Separately applicable third-party components retain their own terms; this
primary-policy acceptance does not waive supplemental obligations or select
an OR-license branch.

## Microsoft.SqlServer.Types 170.1000.7

Publisher: Microsoft. The complete, unchanged
[license.md](eng/licenses/Microsoft.SqlServer.Types/170.1000.7/license.md)
accompanies this notice, including its English and French provisions. The
[official exact-version package license](https://www.nuget.org/packages/Microsoft.SqlServer.Types/170.1000.7/License)
also reproduces the evaluation terms.

The document is titled **MICROSOFT PRE-RELEASE SOFTWARE LICENSE TERMS /
MICROSOFT SQL SERVER VNEXT COMMUNITY PREVIEW** and states **TERM until
09/30/2022**. It describes internal evaluation/feedback, excludes testing in a
live operating environment absent another Microsoft agreement, and includes
restrictions on publishing copies, transfer and commercial hosting.

The [repository owner accepts Microsoft library licenses](https://github.com/brendankowitz/nachos/pull/6#issuecomment-6083936795)
for distribution (reconfirmed 2026-10-28); this package is not a release hold.

This package is not relicensed MIT. Any applicable third-party terms and
required notices remain obligations. Copying this notice and the license
document neither resolves the governing-terms question nor waives it.

## Ordinary o200k_base tokenization

`TiktokenTokenCounter` is Nachos's own managed counter. Its vocabulary is read from
the MIT-licensed `Microsoft.ML.Tokenizers.Data.O200kBase` 2.0.0 package and stays
there, not in a new vendored data file. It implements by hand the ordinary-text
pretokenization pattern and the byte-pair merge rule of OpenAI tiktoken, and
recognizes no special tokens.

The test vectors in `test/Nachos.Core.Tests/Tokens` are the output of tiktoken
0.14.0 on generated text; `generate_o200k_vectors.py` there reproduces them.

The non-public resource name `o200k_base.tiktoken.deflate` is an explicit
compatibility dependency. Initialization fails closed unless its compressed
SHA-256 is `88b2a54dcedc68d39b1af4b8dc744adba8eca01310b7d07a687f1add3be75524`.
The frozen [feasibility evidence](research/token-feasibility/README.md) records
its equivalence to the canonical vocabulary with SHA-256
`446a9538cb6c348e3516120d7c08b09f57c36495e2acfffe59a5bf8b0cfb1a2d`.
Dependency/resource changes require renewed identity verification, not a
fallback to special-token counting.

The existing packages' complete licenses and third-party notices must still
accompany redistribution. Their OpenAI tokenizer/vocabulary notice and the
retained tiktoken 0.14.0 license in the frozen bundle give the following terms
for the pattern and merge rule:

MIT License

Copyright (c) 2022 OpenAI, Shantanu Jain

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

## Unicode 16.0.0 character data

`src/Nachos.Core/Tokens/O200k/UnicodeClasses.g.cs` is generated from Unicode data
files and compiled into `Nachos.Core`. Approved by the owner on 2026-12-29,
Unicode 16.0.0 data files only: another version needs a new approval.

| File, under `https://www.unicode.org/Public/16.0.0/ucd/` | SHA-256 |
|---|---|
| `UnicodeData.txt` (general categories) | `ff58e5823bd095166564a006e47d111130813dcf8bf234ef79fa51a870edb48f` |
| `PropList.txt` (`White_Space`) | `53d614508e2a0b2305a8aa21cd60d993de9326cdf65993660dfcce4503548583` |
| `CaseFolding.txt` (checked by the generator, not copied) | `6f1f9c588eb4a5c718d9e8f93b782685e5c7fec872cf05e8e6878053599e09bb` |

The licence, from `https://www.unicode.org/license.txt`:

```text
UNICODE LICENSE V3

COPYRIGHT AND PERMISSION NOTICE

Copyright © 1991-2026 Unicode, Inc.

NOTICE TO USER: Carefully read the following legal agreement. BY
DOWNLOADING, INSTALLING, COPYING OR OTHERWISE USING DATA FILES, AND/OR
SOFTWARE, YOU UNEQUIVOCALLY ACCEPT, AND AGREE TO BE BOUND BY, ALL OF THE
TERMS AND CONDITIONS OF THIS AGREEMENT. IF YOU DO NOT AGREE, DO NOT
DOWNLOAD, INSTALL, COPY, DISTRIBUTE OR USE THE DATA FILES OR SOFTWARE.

Permission is hereby granted, free of charge, to any person obtaining a
copy of data files and any associated documentation (the "Data Files") or
software and any associated documentation (the "Software") to deal in the
Data Files or Software without restriction, including without limitation
the rights to use, copy, modify, merge, publish, distribute, and/or sell
copies of the Data Files or Software, and to permit persons to whom the
Data Files or Software are furnished to do so, provided that either (a)
this copyright and permission notice appear with all copies of the Data
Files or Software, or (b) this copyright and permission notice appear in
associated Documentation.

THE DATA FILES AND SOFTWARE ARE PROVIDED "AS IS", WITHOUT WARRANTY OF ANY
KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF
MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT OF
THIRD PARTY RIGHTS.

IN NO EVENT SHALL THE COPYRIGHT HOLDER OR HOLDERS INCLUDED IN THIS NOTICE
BE LIABLE FOR ANY CLAIM, OR ANY SPECIAL INDIRECT OR CONSEQUENTIAL DAMAGES,
OR ANY DAMAGES WHATSOEVER RESULTING FROM LOSS OF USE, DATA OR PROFITS,
WHETHER IN AN ACTION OF CONTRACT, NEGLIGENCE OR OTHER TORTIOUS ACTION,
ARISING OUT OF OR IN CONNECTION WITH THE USE OR PERFORMANCE OF THE DATA
FILES OR SOFTWARE.

Except as contained in this notice, the name of a copyright holder shall
not be used in advertising or otherwise to promote the sale, use or other
dealings in these Data Files or Software without prior written
authorization of the copyright holder.
```

## cl100k_base chunking

`Cl100kBaseTokenizer` sizes message chunks for OpenAI embedding models with the
MIT-licensed `Microsoft.ML.Tokenizers.Data.Cl100kBase` 2.0.0 package (alongside
`Microsoft.ML.Tokenizers`). The vocabulary remains in Microsoft's package, not a
new vendored data file; its ordinary-text pretokenization pattern comes from
OpenAI tiktoken, under the same MIT terms and copyright (c) 2022 OpenAI,
Shantanu Jain reproduced in the o200k_base section above. Special-token
recognition is disabled.

The non-public resource name `cl100k_base.tiktoken.deflate` is an explicit
compatibility dependency. Initialization fails closed unless its compressed
SHA-256 is `05dd7477a7feeda8b71eb826b7e4c702e5df6f44c35d6ce4d1ef3f7bfc8a0f36`.
Dependency or resource changes require renewed identity verification. The
package's complete license and third-party notices must still accompany
redistribution.

## Local embeddings: ONNX Runtime and the embedding models

`UseLocalEmbeddings` (in `Nachos.Hosting`, so in the API and worker) runs
sentence-embedding models in-process with `Microsoft.ML.OnnxRuntime` 1.31.1
and its dependency `Microsoft.ML.OnnxRuntime.Managed` 1.31.1, both published
by Microsoft under the **MIT License** (Copyright (c) Microsoft Corporation).
The packages' identical [LICENSE](eng/licenses/Microsoft.ML.OnnxRuntime/1.31.1/LICENSE)
and [ThirdPartyNotices.txt](eng/licenses/Microsoft.ML.OnnxRuntime/1.31.1/ThirdPartyNotices.txt),
the notices of the components compiled into the ONNX Runtime binaries, are
copied unchanged and ship with the API, worker and CLI output.
The managed package's own dependencies (`System.Memory`,
`System.Numerics.Tensors`) are MIT-licensed .NET packages.

Official ONNX Runtime builds send usage telemetry by default (the package's
`Privacy.md`). Nachos sets `ORT_DISABLE_TELEMETRY=1` in its own process before
ONNX Runtime starts, unless the variable is already set (set it to `0` to
allow telemetry), and also calls `OrtEnv.DisableTelemetryEvents()`. On Linux
and macOS a variable set by .NET code does not reach native code, so there the
hosts must have it in their environment (they log a warning when they had to
set it themselves); the AppHost and CI set it.

No model is bundled in this repository or any package: `nachos models fetch`
downloads the pinned files from Hugging Face on the operator's request. The
catalog pins `BAAI/bge-small-en-v1.5` (MIT) and
`sentence-transformers/all-MiniLM-L6-v2` (Apache-2.0) at fixed revisions and
SHA-256 hashes (`src/Nachos.Core/Llm/LocalEmbeddingModel.cs`). Anyone who
redistributes those model files takes on their licence terms, including the
Apache-2.0 attribution and NOTICE conditions for MiniLM.

## Model Context Protocol C# SDK 2.4.1

The API's MCP endpoint, `Nachos.Mcp` and the CLI's `nachos mcp` use
`ModelContextProtocol` and `ModelContextProtocol.Core` 2.4.1, and the API also
`ModelContextProtocol.AspNetCore` 2.4.1
(© Model Context Protocol a Series of LF Projects, LLC.), published under the
**Apache License 2.0** from
[modelcontextprotocol/csharp-sdk](https://github.com/modelcontextprotocol/csharp-sdk).
They are used unmodified. The packages carry no license file of their own. The
repository's `LICENSE` and `THIRD-PARTY-NOTICES.txt`, at the commit the packages
name (`668a3f817e379f3b74353328ea75b9ac476c56eb`), are reproduced at the end of
this section and must accompany a redistributed build; this file ships with the
API and CLI output. `LICENSE` holds the Apache-2.0 text, the MIT text for
contributions that are not relicensed yet, and a paragraph that puts
documentation under CC-BY-4.0. `THIRD-PARTY-NOTICES.txt` holds the notices for
mcpdotnet (MIT), Polyfills (MIT) and URI Template Tests (Apache-2.0). The
repository has no `NOTICE` file at that commit.

The advisory GHSA-x863-g495-4cjc concerns servers that keep sessions. It is
inconsistent about which version fixes it, so Nachos does not rely on the
package version: `/mcp` runs stateless and never issues or uses a session id,
which a test enforces. Do not change that setting without reviewing the
advisory.

`LICENSE`:

```text
The MCP project is undergoing a licensing transition from the MIT License to the Apache License, Version 2.0 ("Apache-2.0"). All new code and specification contributions to the project are licensed under Apache-2.0. Documentation contributions (excluding specifications) are licensed under CC-BY-4.0.

Contributions for which relicensing consent has been obtained are licensed under Apache-2.0. Contributions made by authors who originally licensed their work under the MIT License and who have not yet granted explicit permission to relicense remain licensed under the MIT License.

No rights beyond those granted by the applicable original license are conveyed for such contributions.

---

                                 Apache License
                           Version 2.0, January 2004
                        http://www.apache.org/licenses/

   TERMS AND CONDITIONS FOR USE, REPRODUCTION, AND DISTRIBUTION

   1. Definitions.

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
      submitted to the Licensor for inclusion in the Work by the copyright
      owner or by an individual or Legal Entity authorized to submit on behalf
      of the copyright owner. For the purposes of this definition, "submitted"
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

   2. Grant of Copyright License. Subject to the terms and conditions of
      this License, each Contributor hereby grants to You a perpetual,
      worldwide, non-exclusive, no-charge, royalty-free, irrevocable
      copyright license to reproduce, prepare Derivative Works of,
      publicly display, publicly perform, sublicense, and distribute the
      Work and such Derivative Works in Source or Object form.

   3. Grant of Patent License. Subject to the terms and conditions of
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

   4. Redistribution. You may reproduce and distribute copies of the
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

   5. Submission of Contributions. Unless You explicitly state otherwise,
      any Contribution intentionally submitted for inclusion in the Work
      by You to the Licensor shall be under the terms and conditions of
      this License, without any additional terms or conditions.
      Notwithstanding the above, nothing herein shall supersede or modify
      the terms of any separate license agreement you may have executed
      with Licensor regarding such Contributions.

   6. Trademarks. This License does not grant permission to use the trade
      names, trademarks, service marks, or product names of the Licensor,
      except as required for reasonable and customary use in describing the
      origin of the Work and reproducing the content of the NOTICE file.

   7. Disclaimer of Warranty. Unless required by applicable law or
      agreed to in writing, Licensor provides the Work (and each
      Contributor provides its Contributions) on an "AS IS" BASIS,
      WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or
      implied, including, without limitation, any warranties or conditions
      of TITLE, NON-INFRINGEMENT, MERCHANTABILITY, or FITNESS FOR A
      PARTICULAR PURPOSE. You are solely responsible for determining the
      appropriateness of using or redistributing the Work and assume any
      risks associated with Your exercise of permissions under this License.

   8. Limitation of Liability. In no event and under no legal theory,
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

   9. Accepting Warranty or Additional Liability. While redistributing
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

---

MIT License

Copyright (c) 2024-2026 Model Context Protocol a Series of LF Projects, LLC.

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

---

Creative Commons Attribution 4.0 International (CC-BY-4.0)

Documentation in this project (excluding specifications) is licensed under
CC-BY-4.0. See https://creativecommons.org/licenses/by/4.0/legalcode for
the full license text.
```

`THIRD-PARTY-NOTICES.txt`:

```text
The MCP C# SDK uses third-party libraries or other resources that may be
distributed under licenses different than the MCP C# SDK software.

In the event that we accidentally failed to list a required notice, please
bring it to our attention. Post an issue or email us:

           dotnet@microsoft.com

The attached notices are provided for information only.

License notice for mcpdotnet
----------------------------

MIT License

Copyright (c) 2024 Peder Holdgaard Pedersen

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

License notice for Polyfills
----------------------------------

The MIT License (MIT)

Copyright (c) .NET Foundation and Contributors

All rights reserved.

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

License notice for URI Template Tests
-------------------------------------

Copyright 2011- The Authors

Licensed under the Apache License, Version 2.0 (the "License");
you may not use this file except in compliance with the License.
You may obtain a copy of the License at

    http://www.apache.org/licenses/LICENSE-2.0

Unless required by applicable law or agreed to in writing, software
distributed under the License is distributed on an "AS IS" BASIS,
WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
See the License for the specific language governing permissions and
limitations under the License.
```
