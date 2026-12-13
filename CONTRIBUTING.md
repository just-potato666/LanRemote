# 贡献指南与贡献者许可声明（Contributing & CLA）

感谢您关注并希望为 **邻控（LanRemote）** 提交 Bug 修复、性能优化或功能建议！

## 一、 贡献者许可协议（CLA）重要声明

由于邻控采用 **“个人非商业免费 + 商业授权付费”** 的双许可架构，为保障项目能够合法向企业客户授予商业许可而不会引发第三方版权纠纷，**当您向本仓库提交任何 Pull Request（PR）、代码补丁（Patch）、文档或资源文件时，即视为您已阅读、理解并不可撤销地同意以下条款**：

1. 您保证所提交的代码或内容为您本人原创，或者您已拥有足够的合法权利进行提交，且未侵犯任何第三方知识产权。
2. 您授予项目权利人（即 `LICENSE` 中载明的版权及许可人）一项**全球范围、免版税、永久、不可撤销、非独占、可转授权的许可**，允许权利人在邻控的**个人非商业许可**及各类**商业许可 / OEM 授权版本**中使用、复制、修改、集成、打包并分发您的贡献内容。
3. 本条款不影响您对自己原创贡献内容在其他独立项目中的原始权利。

> 如您不同意上述条款，请勿提交代码合并请求；您仍可在符合 `LICENSE` 的前提下于本地自由研究。

---

## 二、 本地开发环境要求

- Windows 10 / 11 x64
- [.NET 10 SDK](https://dotnet.microsoft.com/)（含 Windows Desktop Workload）
- Visual Studio 2022/2026 或 VS Code / `dotnet` CLI

### 构建与验证步骤

```powershell
# 编译 Release 版本
dotnet build src/LanRemote.csproj -c Release

# 发布压缩单文件绿色版
dotnet publish src/LanRemote.csproj -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true `
  -p:EnableCompressionInSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -o src/bin/publish
```

---

## 三、 提交规范

1. 在提交新功能或复杂修复前，建议先开启 Issue 讨论设计边界，避免重复工作。
2. 代码规范：
   - 严禁绕过本地 TLS / HMAC 鉴权、Windows DPAPI 保护或私网范围校验（`LanNetworkPolicy`）。
   - 核心服务与异步回调需确保无跨线程竞争与原生 DXGI/COM 句柄泄漏。
   - 代码注释与提交说明推荐清晰严谨的简体中文或英文技术描述。
3. 提交 PR 时请附带影响范围说明及本地编译/测试通过截图或日志摘录。
