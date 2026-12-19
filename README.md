# Lazuli

Aplicativo desktop para trabalhar com scripts Lua/Luau, construído com .NET 10 e Avalonia para Windows.

## Desenvolvimento

Requer o SDK .NET 10.

```powershell
dotnet build Lazuli.slnx
dotnet run --project src/Lazuli.UI
dotnet run --project tests/Lazuli.RegressionTests
```

Para compilar o app com Solara, Xeno, Madium e o conector Quorum:

```powershell
dotnet build src/Lazuli.UI -c Debug -p:Backend=all
```

A DLL do Quorum não é distribuída no código-fonte. Para incluí-la na sua build, informe
`-p:QuorumApiPath="C:\caminho\QuorumAPI.dll"`. No Windows, o projeto também procura
`QuorumAPIMulti\QuorumAPI.dll` em Downloads. Sem essa DLL, o código e os testes com APIs
simuladas compilam, mas o Quorum não pode conectar. Os demais backends continuam disponíveis.

Os arquivos nativos das bases Quorum são preparados no primeiro Attach, sem instalar todas
as bases junto com o app. O Solara, padrão do modo Auto, pode preparar seus arquivos em
segundo plano quando selecionado.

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
