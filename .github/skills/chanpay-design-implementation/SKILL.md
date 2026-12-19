---
name: chanpay-design-implementation
description: Guide ChanPay design and implementation against its requirements. Use when designing or implementing the Blazor front end, ASP.NET Azure Functions back end, Cosmos DB transactions, or event payment workflows in this repository.
---

# ChanPay design and implementation

1. Read `docs/requirements.md` and `docs/CopilotChat-summary-requirements.md` before making design decisions. Distinguish confirmed requirements from proposals and unresolved questions; do not silently change a requirement.
2. For Azure work, use the available Azure best-practices and relevant Azure preparation or validation skills. Use Microsoft Learn MCP to check current support and documentation for .NET, Functions Flex Consumption, and Cosmos DB. Verify hosting and SDK compatibility rather than assuming it. For Bicep, consult the Bicep MCP for resource schemas and best practices, then compile and review templates before any deployment.
3. Design and test account updates, history, retries, concurrent operations, and reversal together. Cosmos DB transactional batches are limited to one logical partition; separately address global sequential account allocation and account creation consistency. Preserve the reversal rule even when the original recipient has insufficient funds.
4. Check the user workflows against the requirements: event isolation; role boundaries; QR and manual identification; account-card PDF and reissue; salary, payments, bank operations, and all-account history. Cover insufficient funds, duplicate reversals, account-number exhaustion, and concurrent requests with focused tests when implementing them.
5. For UI work, check the supported browsers, device orientations, camera, audio, accessible Japanese wording, red theme, and low-bandwidth assumptions. If Fluent UI Blazor is selected, consult its MCP documentation and check that its documented version matches the chosen component package. Do not treat this MCP registration as a decision to adopt the package.
6. Record design alternatives and unresolved technical validation separately from approved requirements. Run the smallest relevant tests or checks and report any unverified behavior.

## References

- [Visual Studio agent skills](https://learn.microsoft.com/en-us/visualstudio/ide/copilot-agent-skills)
- [Microsoft Learn MCP](https://learn.microsoft.com/en-us/training/support/mcp-developer-reference)
- [Azure MCP in Visual Studio](https://learn.microsoft.com/en-us/azure/developer/azure-mcp-server/get-started/tools/visual-studio)
- [Bicep MCP](https://learn.microsoft.com/en-us/azure/azure-resource-manager/bicep/bicep-mcp-server)
- [Cosmos DB transactional batches](https://learn.microsoft.com/en-us/azure/cosmos-db/transactional-batch)
- [Fluent UI Blazor MCP](https://github.com/microsoft/fluentui-blazor/tree/dev/src/Tools/McpServer)
