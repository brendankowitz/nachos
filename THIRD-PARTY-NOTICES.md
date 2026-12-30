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
They are used unmodified. The packages carry no license file of their own, so
release producers must supply the Apache-2.0 text with a redistributed build.

The advisory GHSA-x863-g495-4cjc concerns servers that keep sessions. It is
inconsistent about which version fixes it, so Nachos does not rely on the
package version: `/mcp` runs stateless and never issues or uses a session id,
which a test enforces. Do not change that setting without reviewing the
advisory.
