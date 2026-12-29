# 随附程序的第三方声明

`skills-program.zip` 是技能库的后台程序，里面有 12 个程序集。`Longe.` 开头的 10 个由本仓库的源码编译，其中从旧仓迁来的部分按 [runtime/reuse/LICENSE](../runtime/reuse/LICENSE)（MIT）。另外两个原样取自 NuGet：

| 程序集 | 包和版本 | 版权 | 许可 | 用来做什么 |
| --- | --- | --- | --- | --- |
| `YamlDotNet.dll` | [YamlDotNet](https://www.nuget.org/packages/YamlDotNet/18.1.2) 18.1.2 | Copyright (c) Antoine Aubry and contributors | MIT | 读 `SKILL.md` 开头的声明 |
| `Microsoft.Extensions.AI.Abstractions.dll` | [Microsoft.Extensions.AI.Abstractions](https://www.nuget.org/packages/Microsoft.Extensions.AI.Abstractions/10.9.0) 10.9.0 | © Microsoft Corporation. All rights reserved. | MIT | 只因 `Longe.Core.Contracts` 引用它而带上，技能库不调用模型 |

两者的许可原文相同：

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
