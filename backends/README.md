# Backends (plugins)

The app knows no backend at compile time. At startup it looks for folders `backends\<id>\` next to `Lazuli.exe`, reads
each `backend.json` manifest, verifies the files against the hashes in it, and only then loads the plugin DLL.
A backend implements `IBackendFactory` / `IRunSession` from `Lazuli.Contracts` (list clients, attach, run a script, kill, log lines).

## How a backend is chosen

1. **Settings → Interface** stores `BackendId` in `%APPDATA%\Lazuli\settings.json`.
2. At startup: the chosen id if it exists, otherwise the only installed backend, otherwise the built-in demo.
3. Any failure (missing file, wrong hash, bad manifest) falls back to the demo and prints a warning in the Output panel.
4. With no saved id and **more than one** backend installed, the app uses the first of `solara > madium > xeno` (so an app updated from a Solara-only build stays on Solara, and Xeno, which needs
   administrator rights, is never the default when another backend exists). Only backends outside that list get no guess: demo mode, with a warning naming them.
5. Changing the backend in Settings (Simple and Detailed layouts) asks for confirmation and restarts the app, like switching the layout. Cancelling leaves everything as it was.

## Folder layout

```
backends\solara\
  Lazuli.Backend.Solara.dll        the plugin (the manifest's "assembly")
  Lazuli.Backend.Solara.deps.json
  backend.json                     manifest generated at build time (SHA-256 of every file)
```

```json
{ "id": "solara", "displayName": "Solara", "assembly": "Lazuli.Backend.Solara.dll",
  "factory": "Lazuli.SolaraBackend.SolaraFactory", "contractVersion": 1, "requiresAdmin": false,
  "files": { "Lazuli.Backend.Solara.dll": "<sha256>", "Lazuli.Backend.Solara.deps.json": "<sha256>" } }
```

## Writing a backend

1. A `net10.0` project in `backends\Lazuli.Backend.<Name>\` with a `ProjectReference` to `Lazuli.Contracts` and `Private="false"`
   (so the UI and the plugin share one copy of the contract types).
2. Set `BackendId`, `BackendDisplayName`, `BackendFactory` and `BackendRequiresAdmin` in the csproj and add
   `<Import Project="..\Backend.targets" />` (see `Lazuli.Backend.Solara.csproj`). That generates `backend.json` after every build.
3. To bundle it into the app, copy the project's output to `backends\<id>\` next to the exe
   (`dotnet build src\Lazuli.UI -p:Backend=solara` does this for Solara).

## Solara backend (`Lazuli.Backend.Solara`)

Does what the official Solara launcher does with `SolaraV3.dll`: `SetEventSink`, `Start(guid)` and the local HTTP bridge
(`scan_clients`, `Attach`, `execute_script`).

- **The DLL is third-party and not in this repository.** On first use the app downloads `SolaraV3.dll` from the official Solara site
  (`https://getsolara.dev/download/v3/manifest.json`, with the `.gg` mirrors), checks size and SHA-256 against that manifest and
  keeps it in `%LOCALAPPDATA%\Lazuli\backends\solara\dll\`. It is downloaded in the background right after startup and re-checked on every start.
  For offline development you can bundle a local copy with `-p:SolaraDir=<folder containing SolaraV3.dll>`.
- **CET is turned off (`CetCompat=false`) for this build and for Debug builds:** the DLL's protected code is incompatible with the shadow stack the
  .NET apphost enables by default (the process dies with `0xC0000409` right after Attach). The official launcher doesn't use CET either.
- **Files written by the DLL:** `CHRS`, `PLTBL`, `DLCTBL_FRTS` and `DEBUG.txt` in `bin\` next to the exe, like the official launcher.
- Debug trace: `LAZULI_SOLARA_TRACE=1` writes `bin\host-trace.txt` (bridge requests and DLL events).
- No administrator rights needed. The DLL still sends its own telemetry and checks Solara's ban lists, as in the official app.

## Security: what the hash check does and doesn't do

The `backend.json` hashes detect **corruption or accidental changes**. They do **not** prove who made a plugin: anyone who can write to
`backends\` can ship a plugin with a matching manifest, and a loaded plugin runs with the app's permissions. Only install backends from sources you trust,
and keep the app in a folder that only you can write to (the default per-user install folder is).

## Xeno backend (`Lazuli.Backend.Xeno`)

Liga a UI ao `Xeno.dll` oficial (xeno.now). O wrapper P/Invoke vive no próprio plugin (`XenoApi.cs`) e **só carrega uma DLL cujo SHA-256 esteja na lista de versões conferidas**
(`Xeno.KnownDllHashes`; hoje só a 1.3.65, `64CF8563…B07A`). Os 4 nativos que vêm com ela (libcurl, libcrypto, libssl, zlib1) também têm o hash conferido.

- **O Xeno não vai dentro do Lazuli.** É de terceiros e os antivírus o marcam como injetor; embutir faria o Lazuli inteiro ser marcado. No primeiro Attach o plugin procura o pacote oficial
  que o usuário baixou (a pasta extraída ou o `.zip` em Downloads, Desktop e Documents, e pastas `Xeno` conhecidas), confere cada arquivo e guarda uma cópia conferida em
  `%LOCALAPPDATA%\Lazuli\backends\xeno\dll`. Do `.zip` só lê os 5 arquivos esperados pelo nome (nunca extrai caminhos do zip). Sem o Xeno no PC, o Output diz o que fazer.
- **Atualização:** o plugin lê `version.txt` e `supportedVersions.json` do site que o app oficial já consulta (só leitura; nada é enviado; tamanho limitado e formato validado).
  Se há Xeno mais novo, avisa (e diz se o Lazuli já o suporta). Uma versão nova entra em `KnownDllHashes` **depois de conferida** e chega pela atualização do Lazuli;
  não há download automático de binário sem hash conhecido (não existe link estável nem assinatura para confiar).
- **Versão do Roblox:** a última de `supportedVersions.json` é a versão suportada; o diálogo de versão baixa o Roblox oficial dela (o Xeno injeta em runtime, então serve) e o Attach avisa se o Roblox aberto
  não está na lista.
- **Precisa de administrador** (o Xeno escreve na memória do Roblox). Viola os termos do Roblox: risco de banimento. O Xeno ainda busca `code.lua` e offsets remotos por conta própria.
- Recursos: lista de clientes, executar por PID e encerrar o Roblox. Não emite `LogStream`.
- Só para desenvolvimento: `-p:XenoDir=<pasta com os arquivos>` empacota uma cópia ao lado do plugin (o localizador a usa primeiro).
- **Testado:** localizador e leitura da rede (18 casos, com os arquivos oficiais reais: hash errado, zip incompleto, nome `../` no zip, zip corrompido). **Não testado em execução com o Roblox.**

## Madium backend (`Lazuli.Backend.Madium`)

O app faz o papel do `Madium.exe`: é o **servidor** de `\.\pipe\madium` (mesmo SDDL do exe: qualquer usuário, integridade baixa) e o `Madium.dll`,
já dentro do Roblox patchado, conecta como cliente. Protocolo decodificado por captura (veja `re-lab\analysis\madium\NOTES.md`):
quadros `[u32 tamanho][u32 tipo + campos]`; DLL→app: HELLO(2), snapshot de configurações(5) e OUTPUT(1); app→DLL: snapshot(5), SETTING(2) e EXECUTE(1).
Build: `dotnet build src\Lazuli.UI -p:Backend=madium`.

- **O Lazuli monta o Roblox patchado.** O Madium publica um manifesto **público e sem login**: `https://165.245.199.89/manifest.json` (nome, tamanho e SHA-256 de `Madium.dll`, `RobloxPlayerBeta.dll`
  e `cache.bin`) e `/endpoints/madiumversion` (versão do app e do Roblox que o patch serve). O botão *Install supported version* baixa o Roblox oficial para `%LOCALAPPDATA%\Lazulioblox\<versão>`
  (o Roblox instalado nunca é tocado), baixa os 3 arquivos do manifesto conferindo tamanho e SHA-256, guarda o `RobloxPlayerBeta.dll` original como `RobloxPlayerBeta_old.dll`, põe os arquivos novos
  e os marcadores `Madium.version` e `Madium.cache-added` (conferido contra uma instalação feita pelo próprio Madium 3.0.0: mesmos arquivos, mesmos hashes). Só aceita URLs do **mesmo host** do manifesto,
  sem seguir redirecionamentos; se algo falha no meio, o `RobloxPlayerBeta.dll` original volta ao lugar. O hash vem do mesmo servidor do arquivo: garante download íntegro, **não autoria** (a mesma confiança de usar o Madium).
  Um Roblox já patchado pelo app do Madium (em `Roblox\Versions`) também vale e é usado antes de baixar.
- **Attach rápido:** olha os Roblox abertos; se nenhum é o patchado, **falha na hora** dizendo qual versão o Madium precisa e o app abre o diálogo *Version mismatch* (*Restart Roblox on it* abre direto a pasta patchada).
  Precisa do `Madium.exe` **fechado** (ele também quer o pipe). Sem administrador. Avisa se o Madium publicar arquivos do patch mais novos que os do Roblox patchado aberto.
- **Segurança:** o pipe é aberto a qualquer processo local. O backend só aceita clientes cujo processo é `RobloxPlayerBeta` e cujo HELLO traz o mesmo pid que o Windows informa,
  limita o quadro a 4 MB e ignora tipos desconhecidos. Mesmo assim, não rode com o pipe exposto em máquina compartilhada.
- **Testado** com um cliente simulado (13 casos, incluindo pid falso, quadro enorme e quadro truncado) **e ao vivo com o Madium.dll real** (25/11/2026): attach, execução de script, `print`/`warn`/`error` de volta ao app, e o DLL reconecta a um servidor novo com o Roblox já aberto. Ainda não testado dentro da UI do Lazuli, nem com vários clientes ao mesmo tempo.
- Níveis de saída = enum `MessageType` do Roblox (visto: print 0, warn 2, error 3). O quadro tipo 5 de 8 bytes (fim) é ignorado.
- O `Madium.dll` é de terceiros (Themida), com backend próprio e telemetria que não controlamos; o app não o redistribui.

### Contrato: versão do alvo (membros opcionais de `IRunSession`)
`FindTargetInstall(version)`, `CanDownloadTargetVersion` e `TargetVersionHelp` deixam o backend dizer onde a versão suportada já está e se o app pode baixá-la.
Têm implementação padrão (null / true / null), então backends antigos continuam iguais. O app confere a pasta indicada (`RobloxDeployer.IsSafeInstallDir`): nome = versão,
dentro de `%LOCALAPPDATA%\Lazuli
oblox` ou `%LOCALAPPDATA%\Roblox\Versions`, sem links simbólicos e com o `RobloxPlayerBeta.exe`.

## Quando o Roblox exige atualização

O diálogo de versão mostra, além da versão que o backend suporta: a versão LIVE do Roblox (API oficial `clientsettings.roblox.com`) e o que o rastreador comunitário **weao.xyz**
(`/api/status/exploits`, só leitura, User-Agent `WEAO-3PService` como a documentação pede, cache de 10 min) diz do backend (versão, Roblox suportado e se está marcado como atualizado).
Tudo isso é **só informação**: nenhum desses dados decide caminho, comando ou o que é executado, e qualquer falha (sem rede, 429, formato estranho) simplesmente some do diálogo.
Se o Roblox for mais novo que o suportado, o texto diz para **não deixar o Roblox se atualizar** (quebra a injeção) e ficar na versão suportada ou esperar a atualização do backend.
Cada backend sabe sua versão suportada por um caminho: Solara (`supportedClient` do manifesto oficial), Xeno (`supportedVersions.json` oficial), Madium (`/endpoints/madiumversion`).

## Como cada backend se mantém atualizado

O Lazuli se atualiza sozinho (manifesto assinado, hash conferido, rollback). A atualização leva o `Lazuli.exe` e **todas** as pastas `backends\<id>\` (código nosso). O que cada backend usa de terceiros:

| Backend | Parte de terceiros | Como atualiza | O que fica manual |
|---|---|---|---|
| **Solara** | `SolaraV3.dll` | Sozinho: manifesto oficial (`getsolara.dev`) com tamanho e SHA-256; usa a última verificada se estiver sem rede. | Nada. |
| **Xeno** | `Xeno.dll` + 4 nativos | Avisa quando sai versão nova e lê a lista oficial de Roblox suportados. Aceita só hashes conhecidos. | Baixar o pacote novo de xeno.now; o Lazuli adiciona o hash da versão nova depois de conferi-la. |
| **Madium** | `Madium.dll`, `RobloxPlayerBeta.dll` e `cache.bin` do patch | Sozinho: o Lazuli lê o manifesto público do Madium (versão do Roblox e dos arquivos), baixa o Roblox oficial e aplica o patch, tudo conferido por SHA-256. Avisa quando há patch novo e se o protocolo do DLL tiver versão não testada. | Só o protocolo: se o Madium mudar o formato do pipe, é preciso recapturar (`re-lab\scripts\pipelog`). |
| Velocity/Quorum | injetor com Themida, anti-VM | **Não incluído:** atualiza-se sozinho a partir do GitHub de um anônimo, sem verificação. | — |

### Versões testadas

| Backend | Testado com | Roblox |
|---|---|---|
| Solara | SolaraV3.dll 3.2.22 | o do `supportedClient` do manifesto |
| Xeno | 1.3.65 (`64CF8563…`) | `version-2c6fd5e09aaf4cfa` (última da lista oficial em 25/11/2026) |
| Madium | app 3.0.0, protocolo do DLL `2.0.0` | `version-2c6fd5e09aaf4cfa` |

### Exe único
`scripts\make-update.ps1` compila os três plugins, embute-os no `Lazuli.exe` (`-p:Backend=all -p:EmbedBackends=true`) e o exe os extrai para `backends\<id>\` ao se instalar.
Sem escolha em Configurações > Backend, vale a primeira opção de `solara > madium > xeno` (assim quem vem de um app só com Solara continua nele, e o Xeno, que pede administrador, nunca é o padrão se houver outra).
O pacote **não** pode conter arquivos de terceiros (o script confere: Solara, Xeno, `Madium.dll`, `cache.bin`, `RobloxPlayerBeta*`).
