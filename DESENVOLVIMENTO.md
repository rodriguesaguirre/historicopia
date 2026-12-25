# Historicópia: funcionamento e desenvolvimento

Backup com linha do tempo para Windows 10 e 11, no espírito do Histórico de Arquivos. Usa os controles
nativos do Windows e o .NET Framework 4.8 (já incluído no Windows 11 e no 10 atualizado): não há nada para instalar.

## Aviso

O Historicópia é gratuito, para uso pessoal, e não substitui um programa profissional de backup. É fornecido no estado em que se encontra, sem garantia de nenhum tipo, e o uso é por sua conta e risco. Nos limites permitidos pela lei, o desenvolvedor não se responsabiliza por perda de dados nem por outros danos decorrentes do uso.

**Segurança:** Um backup bem feito segue a regra 3-2-1: 3 cópias dos dados (a original e mais duas), em 2 tipos de mídia diferentes, com 1 delas fora de casa ou do escritório. Uma pasta de backup no mesmo disco dos arquivos não conta como segunda mídia.

O programa mostra este aviso na primeira abertura e em **Mais > Sobre e avisos** (`NoticeDialog`).

## Idiomas

O programa aparece em português quando o Windows está em português e em inglês nos demais casos. Cada texto fica no código com os dois idiomas lado a lado: `L.T("português", "english")` (`Core\Language.cs`). Para testar o outro idioma, defina a variável de ambiente `HISTORICOPIA_LANG` como `en` ou `pt`.

## Usar

1. Gere o programa (veja **Desenvolver**), copie `dist\Historicopia.exe` e `dist\Historicopia.exe.config` para uma pasta definitiva e abra o
   `Historicopia.exe`.
2. Escolha as pastas, onde guardar (uma pasta local, uma da rede como `\\servidor\pasta`, ou as duas), por quanto tempo
   preservar o histórico e, se quiser, um limite de espaço. A primeira cópia começa ao confirmar.
3. **Agora** mostra o estado atual, com os itens excluídos esmaecidos; os outros pontos mostram as pastas como estavam naquele
   instante. Duplo clique em um ponto leva ao arquivo alterado. Duplo clique em um arquivo abre uma cópia somente leitura, e os
   botões restauram no lugar original ou em outra pasta. **Versões** lista todas as versões de um arquivo.
Se mover o programa, abra-o uma vez no lugar novo: ele corrige a tarefa agendada sozinho.
Para só consultar ou copiar arquivos de outro backup, use **Mais > Abrir outro backup**.

## Recuperar em um computador novo

1. No computador novo, abra o `Historicopia.exe` e, na primeira janela, clique em **Recuperar um backup existente** (depois, em
   **Mais > Recuperar em um computador novo**).
2. Informe onde está o backup (`\\servidor\pasta` ou um disco) e escolha o do computador antigo.
3. Confira para onde vai cada pasta. As do usuário antigo são levadas para as equivalentes do novo, e as de uma unidade que não existe
   vão para a unidade do Windows; dá para mudar cada uma. Clique em **Recuperar**.

- Os arquivos voltam como estavam na última alteração guardada, com datas e atributos. As versões anteriores e os excluídos continuam na linha do
  tempo, sem serem copiados: o computador novo passa a continuar o mesmo backup. O período, os limites e as exclusões também voltam.
- Pode ser interrompido e repetido: o que já está igual é pulado, e o backup só muda de computador no fim.
- O computador antigo, se ainda funcionar, deixa de conseguir gravar nesse backup. Para voltar a ele, faça lá a mesma recuperação.
- Só volta o que chegou ao destino: com os dois destinos, as alterações dos últimos minutos podem estar só no disco do computador antigo.
- Programas, configurações do Windows e pastas que não eram monitoradas não fazem parte do backup.

## Como funciona

- **Monitoramento:** `Historicopia.exe --watch` fica em segundo plano e é avisado pelo Windows quando algo muda, sem varrer o
  disco. O Agendador de Tarefas o inicia no logon e, de hora em hora, o religa se tiver parado. Uma varredura ao iniciar e a
  cada hora cobre o que mudou sem aviso.
- **Uma versão por salvamento:** registrada cerca de 2 s depois da última gravação. Exceções, para não lotar o destino: um arquivo que
  não para de mudar ganha uma versão a cada 10 min; os de 64 MB ou mais, no máximo uma a cada 10 min; e um que
  passe de 30 versões em uma hora, no máximo uma a cada 5 min. A última alteração sempre é guardada.
- **Deltas:** os arquivos são divididos em blocos de ~256 KB conforme o conteúdo, identificados por SHA-256 e
  comprimidos. Só blocos inéditos são gravados, inclusive entre arquivos iguais.
- **Período:** o que for mais antigo que o período sai, menos a versão atual de cada arquivo, por mais velha que seja. Um arquivo excluído
  continua recuperável até a exclusão sair do período. O corte vai até o ponto de referência diário anterior.
- **Limite de espaço:** vale para cada destino. Ao ser ultrapassado, as versões mais antigas saem até sobrar cerca de 20% de folga. Se
  nem a versão atual dos arquivos couber, o programa avisa em vez de apagar. A conferência é feita na varredura de hora em
  hora, então o limite pode ser ultrapassado por algum tempo.
- **Cópias manuais antigas:** feitas em versões anteriores, ficam até você excluí-las (botão direito ou Delete na linha do tempo).
- **Formato:** cerca de uma vez por dia é gravada a árvore completa das pastas; entre uma e outra, um diário recebe cada alteração.
  Versões do programa anteriores ao diário recusam o backup depois da primeira alteração registrada.
- **Troca de computador:** o arquivo `instante.id` do backup anota os caminhos antigos e novos de cada pasta, e a leitura os traduz; nada
  é regravado. Depois disso, versões do programa que não conhecem a troca recusam o backup.
- **Segurança:** nada é alterado no lugar, então uma queda no meio não danifica cópias anteriores. Todo bloco
  é conferido na leitura. **Mais > Verificar integridade** relê o backup inteiro.
- **Dois destinos:** as versões são gravadas na pasta local e enviadas à rede em lotes, cerca de 5 min depois, sem interromper o
  monitoramento. Com a rede fora do ar, o histórico continua na pasta local; com a pasta local fora do ar, vai direto
  para a rede. Quando o ausente volta, a sincronização começa em até 2 min. Cada lado guarda o backup completo. O histórico
  da rede deixa de ser trazido se a unidade local ficar com menos de 5 GB livres.
- **Destino fora do ar:** a janela mostra apenas um aviso e o monitor tenta de novo a cada minuto. As mudanças feitas sem nenhum destino
  disponível são guardadas quando ele volta, mas só no estado em que estiverem nesse momento.
- **Arquivos em uso:** um arquivo bloqueado é tentado de novo por alguns minutos e depois a cada varredura.

## Versão da Microsoft Store

O mesmo programa em um pacote MSIX (`loja\ENVIAR.md` tem o passo a passo). Diferenças, todas em `StorePackage`:

- O monitor é iniciado pela inicialização do Windows (`HistoricopiaMonitor.exe`, uma cópia do programa), e não pelo Agendador. O Windows
  o reabre depois de uma queda ou atualização, mas não há a conferência de hora em hora.
- Configurações, registro e cache ficam na pasta do pacote e saem na desinstalação. O backup fica.
- Na primeira abertura, oferece continuar o que a versão avulsa fazia e desliga o monitoramento dela.
- Não restaura nem grava backup dentro de `AppData`, porque o Windows desviaria os arquivos para uma área só do pacote.

## Limites conhecidos

- Com o PC desligado ou o monitoramento parado, alterações intermediárias não são vistas; ao voltar, entra o estado atual.
- Renomear ou mover aparece como exclusão no lugar antigo e item novo no destino, sem gastar espaço de novo.
- Uma unidade USB monitorada pode não aceitar "Remover com segurança" enquanto o monitor estiver ligado.
- O backup não é criptografado: quem acessa o destino lê os arquivos.
- Não guarda permissões NTFS nem fluxos alternativos, e ignora links simbólicos e junções.
- Arquivos do OneDrive que estão só na nuvem não são baixados nem copiados.

## Desenvolver

Requer o SDK do .NET 10.

```powershell
dotnet test
dotnet publish src\Instante -c Release -o dist
```

- `src\Instante\Core`: motor, sem dependência de interface (`Repository` é o formato em disco; `Recovery`, a troca de computador).
- `src\Instante\UI`: janelas.
- O nome visível fica em `AppPaths` (`AppName` e `FileName`) e no `.csproj`. Ao trocá-lo, acrescente o anterior a `FormerNames`
  para o programa continuar achando os backups e o agendamento. Pastas de código, namespaces e dados mantêm o nome interno, `Instante`.
- `--data <pasta>` usa configuração e tarefa separadas, útil para testes. Configuração e registro normais
  ficam em `%LOCALAPPDATA%\Instante`.
