# Lazuli

Aplicativo desktop para trabalhar com scripts Lua/Luau, construído com .NET 10 e Avalonia para Windows.

## Desenvolvimento

Requer o SDK .NET 10.

```powershell
dotnet build Lazuli.slnx
dotnet run --project src/Lazuli.UI
dotnet run --project tests/Lazuli.RegressionTests
```

Para gerar uma publicação local:

```powershell
dotnet publish src/Lazuli.UI -c Release
```

## Estrutura

- `src/` — interface, contratos e diagnósticos.
- `backends/` — plugins e fixture de desenvolvimento; consulte [backends/README.md](backends/README.md).
- `tests/` — testes de regressão.
- `scripts/` — notas de uso e utilitários de QA da interface.
- `docs/` — notas de arquitetura e [mapa das pastas](docs/PROJECT_LAYOUT.md).

As pastas `dist/`, `release/` e `artifacts/` contêm saídas locais de atualização, publicação e QA; não são fontes do aplicativo. Chaves e ferramentas de assinatura/publicação ficam fora do repositório público.
