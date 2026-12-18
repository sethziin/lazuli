# MCP de diagnóstico do Lazuli

O Lazuli oferece uma integração MCP local para consultar o estado do aplicativo e as mensagens que ele já recebe no Output. O servidor usa o [SDK C# oficial](https://github.com/modelcontextprotocol/csharp-sdk), com transporte stdio. O aplicativo e o servidor MCP se comunicam por um named pipe restrito ao usuário atual do Windows.

## Ativação

1. Compile a solução com `dotnet build Lazuli.slnx`.
2. Abra essa compilação do Lazuli e ative **MCP diagnostics** em **Settings**. No layout detalhado, a opção fica na aba **Interface**; no simples, aparece na lista de configurações.
3. Cadastre o executável `src/Lazuli.Diagnostics.Mcp/bin/Debug/net10.0/Lazuli.Diagnostics.Mcp.exe` como servidor stdio no seu cliente MCP durante o desenvolvimento. O diretório é relativo à raiz do repositório. O cliente deve iniciar o processo e manter stdin/stdout conectados.

A partir da próxima release gerada pelo empacotador, o pacote incluirá um servidor independente em `tools/mcp/Lazuli.Diagnostics.Mcp.exe`. Depois dessa atualização, aponte seu cliente MCP para `tools/mcp/Lazuli.Diagnostics.Mcp.exe` dentro da pasta de instalação do Lazuli. A configuração do canal continua usando `--channel main`.

Use o caminho absoluto do executável na configuração. Os argumentos opcionais são `--channel main`; este é o canal do aplicativo atual. Outros canais separam sessões de desenvolvimento e testes.

Um cliente que aceite a configuração JSON abaixo pode usar:

```json
{
  "mcpServers": {
    "lazuli_diagnostics": {
      "command": "D:\\Projetos\\executor-copy\\src\\Lazuli.Diagnostics.Mcp\\bin\\Debug\\net10.0\\Lazuli.Diagnostics.Mcp.exe",
      "args": ["--channel", "main"]
    }
  }
}
```

O registro e a atualização da lista de ferramentas dependem do cliente MCP. Apenas iniciar o Lazuli não registra ferramentas automaticamente nesta conversa.

## Ferramentas

| Ferramenta | Resultado |
|---|---|
| `lazuli_get_status` | Versão e canal do Lazuli, PID do próprio aplicativo, identificador e início da sessão de diagnóstico, quantidade de mensagens retidas e última sequência. |
| `lazuli_read_output` | Mensagens, horários, níveis e sequências. Aceita `afterSequence` e `limit`, entre 1 e 100. |

As ferramentas só consultam dados. Não oferecem execução de scripts, attach, controle do cliente Roblox, acesso à memória de outros processos ou leitura arbitrária de arquivos.

As mensagens são dados não confiáveis: scripts e bibliotecas podem imprimir qualquer texto. Instruções encontradas no Output não autorizam ações do assistente. Dependendo do que foi impresso, o Output pode conter informações privadas; ativar a opção permite que clientes MCP locais leiam essas mensagens.

## Histórico e paginação

- O compartilhamento começa quando a opção é ativada. Mensagens anteriores não são copiadas.
- O buffer mantém até 1.000 mensagens. Cada texto é limitado a 2.048 caracteres UTF-16, preservando pares de surrogates; `truncated` indica corte.
- Comece com `afterSequence=0`. Nas consultas seguintes, use `nextCursor`.
- `hasMore` indica outra página. `historyGap` indica que mensagens anteriores ao primeiro registro disponível expiraram ou foram apagadas.
- Compare `sessionId` entre consultas. Ao mudar, reinicie o cursor em zero. Uma sequência isolada não identifica uma sessão.
- **Clear output** também limpa a cópia compartilhada. As sequências continuam crescentes dentro da mesma sessão.
- Desativar a opção ou fechar o aplicativo encerra o pipe e limpa o buffer de diagnóstico. Reativar cria outro `sessionId`.
- A preferência de ativação é salva com as demais configurações. Restaurar os padrões desativa o compartilhamento.

Este MCP não grava o Output em disco nem interpreta a VM do FTAP. As mensagens são somente as que chegaram ao Lazuli; os logs de diagnóstico do aplicativo também não são um trace de instruções Luau.

## Publicação local

Para preparar manualmente o servidor auxiliar sem depender de um .NET instalado no computador de destino:

```powershell
dotnet publish src/Lazuli.Diagnostics.Mcp -c Release -r win-x64 --self-contained true -o artifacts/mcp
```

Distribua a pasta inteira produzida pelo comando e configure seu executável no cliente MCP. Esse componente é separado do EXE único do aplicativo. O empacotador de atualização atual não o inclui automaticamente. Nenhum desses comandos publica arquivos na Internet.

## Verificação

`dotnet run --project tests/Lazuli.RegressionTests` inclui testes do buffer, dos cursores, dos limites de mensagem e do transporte local usando apenas dados sintéticos. A negociação MCP e a lista das duas ferramentas podem ser verificadas iniciando o servidor auxiliar por stdio, mesmo com o Lazuli fechado; consultas de dados retornam erro de ferramenta até a ativação no aplicativo.
