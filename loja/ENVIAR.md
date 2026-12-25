# Enviar o Historicópia à Microsoft Store

## 1. Conta e nome (feito em 25/12/2026)

1. Crie a conta de desenvolvedor **individual** em <https://storedeveloper.microsoft.com>.
2. No Partner Center, crie um aplicativo do tipo **MSIX** e reserve o nome **Historicópia**.
3. Em **Gerenciamento do produto > Identidade do produto**, copie para `identidade.txt`:
   `Package/Identity/Name` em `nome`, `Package/Identity/Publisher` em `editor` e `PublisherDisplayName` em `exibido`.

## 2. Gerar o pacote

```powershell
powershell -ExecutionPolicy Bypass -File loja\Empacotar.ps1
```

O arquivo sai em `loja\saida`. Não precisa de certificado: a Store assina o pacote. A cada envio, aumente `versao` em `identidade.txt`
(três números, por exemplo `1.0.1`).

## 3. Política de privacidade

A página é `index.html`, na raiz do projeto, publicada pelo GitHub Pages no repositório público `rodriguesaguirre/historicopia`. É obrigatória para
programas de desktop. No Partner Center, informe:

- **Política de privacidade:** <https://rodriguesaguirre.github.io/historicopia/>
- **Contato de suporte:** <https://github.com/rodriguesaguirre/historicopia/issues>

## 4. Preencher o envio

- **Público:** Privado, com um grupo que contenha o e-mail da sua conta Microsoft. Escolha isso **já no primeiro envio**: depois de público, não dá para voltar a privado.
- **Termos de licença:** o código está publicado sob a GPL v3; se o Partner Center pedir termos próprios, informe também <https://github.com/rodriguesaguirre/historicopia/blob/main/LICENSE>.
- **Preço:** gratuito. **Categoria:** Utilitários e ferramentas.
- **Classificação etária:** responda ao questionário; o programa não tem conteúdo, compras, anúncios nem comunicação entre usuários.
- **Imagens:** `loja\imagens` para português e `loja\imagens\en` para inglês (3 capturas cada) e `loja\saida\icone-loja-300.png` como ícone do bloco 1:1.

Cadastre a listagem em **Português (Brasil)** e em **Inglês (Estados Unidos)**. Os textos em inglês estão na seção seguinte.

### Descrição curta

> Guarda uma versão dos seus arquivos a cada salvamento e permite voltar no tempo para recuperar qualquer uma delas, inclusive de arquivos excluídos.

### Descrição

> O Historicópia acompanha as pastas que você escolhe e guarda uma nova versão de cada arquivo sempre que ele é salvo. Se algo for alterado por engano ou excluído, abra a linha do tempo, encontre o momento certo e restaure.
>
> As versões ficam onde você decidir: em uma pasta local, em uma pasta da sua rede (como um NAS) ou nas duas. Só o que mudou ocupa espaço novo. Se a rede estiver fora do ar, o histórico continua na pasta local e é sincronizado depois.
>
> Trocou de computador? Aponte para o backup e recupere as pastas, com o histórico de versões.
>
> Bom saber: o backup não é criptografado, arquivos do OneDrive que estão só na nuvem não são copiados, e arquivos muito grandes ou que mudam sem parar têm versões mais espaçadas. O programa está em português e inglês.
>
> AVISO: O Historicópia é gratuito, para uso pessoal, e não substitui um programa profissional de backup. É fornecido no estado em que se encontra, sem garantia de nenhum tipo, e o uso é por sua conta e risco. Nos limites permitidos pela lei, o desenvolvedor não se responsabiliza por perda de dados nem por outros danos decorrentes do uso.
>
> SEGURANÇA: Um backup bem feito segue a regra 3-2-1: 3 cópias dos dados (a original e mais duas), em 2 tipos de mídia diferentes, com 1 delas fora de casa ou do escritório.

### Recursos

- Uma versão por salvamento, sem precisar lembrar de fazer backup
- Linha do tempo para ver as pastas como estavam em cada momento
- Arquivos e pastas excluídos continuam recuperáveis
- Backup em pasta local, na rede ou nas duas, com sincronização
- Período de preservação e limite de espaço à sua escolha
- Recuperação completa em um computador novo
- Sem conta, anúncios ou coleta de dados

### Termos de licença (campo de termos adicionais, se houver)

> O Historicópia é gratuito, para uso pessoal, e não substitui um programa profissional de backup. É fornecido no estado em que se encontra, sem garantia de nenhum tipo, e o uso é por sua conta e risco. Nos limites permitidos pela lei, o desenvolvedor não se responsabiliza por perda de dados nem por outros danos decorrentes do uso. Um backup bem feito segue a regra 3-2-1: 3 cópias dos dados (a original e mais duas), em 2 tipos de mídia diferentes, com 1 delas fora de casa ou do escritório.

### Termos de pesquisa (no máximo 7)

backup; histórico de arquivos; versões; recuperar arquivos; arquivos excluídos; NAS; cópia de segurança

### Listagem em inglês

**Short description**

> Saves a version of your files every time you save them and lets you go back in time to recover any of them, including deleted files.

**Description**

> Historicópia watches the folders you choose and keeps a new version of each file whenever it is saved. If something is changed by mistake or deleted, open the timeline, find the right moment and restore it.
>
> Versions are kept where you decide: in a local folder, in a folder on your network (such as a NAS) or in both. Only what changed takes up new space. If the network is down, the history continues in the local folder and is synced later.
>
> New computer? Point to the backup and recover your folders, with the version history.
>
> Good to know: the backup is not encrypted, OneDrive files that are only in the cloud are not copied, and files that are very large or change constantly have versions saved less often. The app is available in English and Portuguese.
>
> DISCLAIMER: Historicópia is free, for personal use, and does not replace professional backup software. It is provided "as is", without warranty of any kind, and you use it at your own risk. To the extent permitted by law, the developer is not liable for data loss or any other damages arising from its use.
>
> SAFETY: A good backup follows the 3-2-1 rule: 3 copies of your data (the original and two more), on 2 different types of media, with 1 of them away from your home or office.

**Features**

- One version per save, with no need to remember to back up
- Timeline to see your folders as they were at each moment
- Deleted files and folders stay recoverable
- Backup to a local folder, the network or both, with syncing
- Retention period and space limit of your choice
- Full recovery on a new computer
- No account, ads or data collection

**License terms:** Historicópia is free, for personal use, and does not replace professional backup software. It is provided "as is", without warranty of any kind, and you use it at your own risk. To the extent permitted by law, the developer is not liable for data loss or any other damages arising from its use. A good backup follows the 3-2-1 rule: 3 copies of your data (the original and two more), on 2 different types of media, with 1 of them away from your home or office.

**Search terms:** backup; file history; versions; recover files; deleted files; NAS; restore

### Justificativa da capacidade `runFullTrust` (Opções de envio)

> Historicópia is a classic Windows desktop application (.NET Framework 4.8, Windows Forms) packaged as MSIX. It needs runFullTrust because it runs as a medium integrity Win32 process. It uses this access to: (1) read the folders the user selects for backup, on any local drive; (2) be notified of file changes in those folders while running in the background; (3) write backup data to a local folder or SMB share chosen by the user; and (4) restore files to their original location. The app does not require elevation, install drivers or services, or send any data to the developer or third parties.

### Observações para certificação

> No account or server is required.
>
> How to test: 1) On first launch, accept the notice ("I have read and agree"); the Settings window opens. Keep or change the suggested folders, choose any empty local folder under "Keep the backup in this local folder", and click OK. 2) Edit and save a text file in a monitored folder; a new entry appears in the timeline a few seconds later. 3) Delete the file; it stays in the list, dimmed. Select it and click "Restore" to bring it back.
>
> The background process (HistoricopiaMonitor.exe) starts at sign-in only after the user confirms the option "Monitor the folders in the background (starts with Windows)". It can be turned off in the app's Settings or in Windows Settings > Apps > Startup. The user interface follows the Windows display language: Portuguese on Portuguese systems, English on all others.

## 5. Depois da aprovação

1. Instale pela Store com a conta incluída no grupo.
2. Ao abrir, aceite trazer as configurações da versão avulsa. O histórico continua, e a versão avulsa deixa de monitorar.
3. Confira se há versões novas e só então apague a pasta `dist`.

## Testar o pacote antes de enviar

Com o Modo de Desenvolvedor ligado (**Configurações do Windows > Sistema > Avançado > Para desenvolvedores**):

```powershell
Add-AppxPackage -Register loja\saida\conteudo\AppxManifest.xml
```
