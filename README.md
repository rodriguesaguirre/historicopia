# Historicópia

**English** | [Português](#português)

Historicópia is a free app for Windows 10 and 11 that saves a new version of your files every time they are saved. If something is changed by mistake or deleted, open the timeline, find the right moment and restore it.

- Backup to a local folder, a network folder (such as a NAS) or both
- Deleted files and folders stay recoverable for the period you choose
- Full recovery on a new computer, including the version history
- No account, no ads, no data collection

This repository holds the source code and the [privacy policy](https://rodriguesaguirre.github.io/historicopia/#en), and receives questions and bug reports in [Issues](https://github.com/rodriguesaguirre/historicopia/issues). Issues are public: do not include personal information or the contents of your files.

![Timeline](loja/imagens/en/1-timeline.png)

### Build

Requires the .NET 10 SDK on Windows. The program runs on .NET Framework 4.8, already included in current Windows versions.

```powershell
dotnet test
dotnet publish src\Instante -c Release -o dist
```

How it works, the known limits and the code layout are described in [DESENVOLVIMENTO.md](DESENVOLVIMENTO.md) (in Portuguese). Licensed under the [GNU GPL v3](LICENSE).

> **Use at your own risk.** Historicópia is free, for personal use, and does not replace professional backup software. It is provided "as is", without warranty of any kind, and you use it at your own risk. To the extent permitted by law, the developer is not liable for data loss or any other damages arising from its use.
>
> **Follow the 3-2-1 rule.** A good backup follows the 3-2-1 rule: 3 copies of your data (the original and two more), on 2 different types of media, with 1 of them away from your home or office.

---

## Português

O Historicópia é um aplicativo gratuito para Windows 10 e 11 que guarda uma nova versão dos seus arquivos a cada salvamento. Se algo for alterado por engano ou excluído, abra a linha do tempo, encontre o momento certo e restaure.

- Backup em uma pasta local, em uma pasta da rede (como um NAS) ou nas duas
- Arquivos e pastas excluídos continuam recuperáveis pelo período que você escolher
- Recuperação completa em um computador novo, com o histórico de versões
- Sem conta, sem anúncios e sem coleta de dados

Este repositório guarda o código-fonte e a [política de privacidade](https://rodriguesaguirre.github.io/historicopia/#pt), e recebe dúvidas e relatos de problemas em [Issues](https://github.com/rodriguesaguirre/historicopia/issues). As mensagens são públicas: não inclua informações pessoais nem o conteúdo dos seus arquivos.

![Linha do tempo](loja/imagens/1-linha-do-tempo.png)

O funcionamento, os limites conhecidos e como compilar estão em [DESENVOLVIMENTO.md](DESENVOLVIMENTO.md). Licença: [GNU GPL v3](LICENSE).

> **Uso por sua conta e risco.** O Historicópia é gratuito, para uso pessoal, e não substitui um programa profissional de backup. É fornecido no estado em que se encontra, sem garantia de nenhum tipo, e o uso é por sua conta e risco. Nos limites permitidos pela lei, o desenvolvedor não se responsabiliza por perda de dados nem por outros danos decorrentes do uso.
>
> **Siga a regra 3-2-1.** Um backup bem feito segue a regra 3-2-1: 3 cópias dos dados (a original e mais duas), em 2 tipos de mídia diferentes, com 1 delas fora de casa ou do escritório.