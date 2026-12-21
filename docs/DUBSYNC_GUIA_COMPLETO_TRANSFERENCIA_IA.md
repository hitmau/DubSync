# DubSync — guia de contexto para transferência a outra IA

> Documento de orientação técnica e funcional. Elaborado a partir do histórico do projeto, da documentação existente e da inspeção do código neste checkout. O **código e o banco atuais prevalecem** sobre este texto. Recursos descritos como históricos ou planejados não devem ser apresentados como validados hoje.

## 1. Resumo executivo

O DubSync é um aplicativo local para construir dublagens de jogos a partir de falas identificadas, revisadas e vinculadas a takes de áudio. O fluxo é: criar um **projeto para o jogo**, obter falas por vídeo, captura em tempo real ou catálogo interno, revisar texto e personagem, produzir e aprovar áudio, mapear gatilhos do jogo e gerar um pacote para reprodução durante a partida.

O produto tem duas interfaces que usam a mesma API Python e o mesmo banco SQLite:

- **Windows Desktop:** WPF/.NET 10, navegação, projetos, captura e revisão nativos. A tela de Dublagem é aberta dentro do app via WebView2; Integração ainda usa o módulo web existente.
- **Interface web local:** FastAPI/Jinja/JavaScript. Continua relevante como implementação de módulos e contrato de API, mesmo quando o uso principal é pelo app Windows.

O **Game Scanner** é um utilitário separado que examina oito aspectos técnicos de um jogo e recomenda uma estratégia de integração. Seu diagnóstico estático não equivale a provar que um hook, plugin ou mod funciona no jogo em execução.

### Estado por etapa

| Etapa | Objetivo | Estado neste checkout |
|---|---|---|
| Fase 0 | Projetos, preferências, navegação e infraestrutura | Implementada no Desktop e no serviço local. |
| Fase 1 | Capturar, catalogar e revisar falas | Vídeo local, YouTube e Captura Real têm código e telas; exigem validação no ambiente e na fonte específica. |
| Fase 2 | Personagens, vozes, geração, revisão e aprovação de takes | Implementada no serviço e acessível no Desktop via WebView2. Depende do provider de TTS configurado. |
| Fase 3 | Perfil do jogo, adapter/plugin, mapeamentos e pacote runtime | Infraestrutura implementada; piloto REPLACED existe. Compatibilidade é por jogo e build. |
| Fase 4 — Hora da Jogatina | Operar dublagens durante o jogo | Área de navegação ainda não representa um runtime genérico pronto para todos os jogos. O piloto REPLACED é específico. |
| Game Scanner | Investigar jogo em oito camadas antes da integração | Aplicativo local separado com exame estático e observação visual opcional. |

### Princípios de modelagem

1. **Projeto = jogo completo.** Vídeos/partes podem representar capítulos, fases, missões ou sessões de captura. Cada parte conserva seus blocos e sessões.
2. **Fala canônica, ocorrência e evidência são entidades diferentes.** Um mesmo texto pode ocorrer várias vezes; uma ocorrência pode ter contexto, tempo e gatilho próprio. Não deduplicar apenas por texto globalmente.
3. **Texto visual e identificador interno não são a mesma prova.** OCR fornece uma leitura da tela; o gatilho determinístico exige observação do runtime ou dados do jogo validados.
4. **Áudio mestre não é o pacote do jogo.** O take aprovado fica preservado; o pacote converte cópias para o formato exigido pelo adapter.
5. **Migrar dados de forma aditiva.** Não apagar projetos, sessões, evidências, perfis vocais, takes, pacotes ou arquivos de usuário ao refatorar interface e schema.

## 2. Mapa do repositório e execução

Raiz deste projeto: `C:\Users\hitma\Documents\GitHub\leitor_legendas\Dupsync`. `LeitorLegendas` é um projeto vizinho usado como referência conceitual para molduras de ROI; não é a base de dados nem a interface executada pelo DubSync.

| Caminho | Responsabilidade |
|---|---|
| `app/main.py`, `app/settings.py` | FastAPI, páginas, rotas de captura e configuração. |
| `projects/` | Ciclo de vida do projeto, vídeos/partes e resumos. |
| `capture/`, `events/`, `ocr/` | Fontes, frames, ROI, OCR, formação de eventos e sessões. |
| `dubbing/` | Personagens, perfis, referências, fila de TTS, takes e revisão. |
| `integration/` | Perfil do jogo, plugins, mapeamentos, pacotes e testes. |
| `database/models.py`, `database/store.py` | Entidades e migrações incrementais SQLite. |
| `desktop/DubSync.Desktop/` | UI WPF e cliente da API local. |
| `game_scanner/` | Investigação técnica independente em oito camadas. |
| `.data/` | Banco, configurações e dados produzidos localmente; não confundir com arquivos versionados. |
| `docs/`, `reports/` | Especificações, handoffs e relatórios históricos. |

O Desktop usa a API local na porta configurada nas preferências (padrão `8766`) e **não migra nem abre o SQLite diretamente**. Arquivos principais de preferências do Windows: `%APPDATA%\DubSync\Desktop\settings.json`, `layout.json` e `my-layout.json`. A configuração do serviço fica em `.data/settings.json`; o banco local normalmente fica em `.data/dubsync.sqlite3`. Confirme esses caminhos no ambiente antes de operar dados reais.

Para publicar o app Windows: `& .\desktop\publish_windows.ps1`, na pasta `Dupsync`. O script produz `desktop\artifacts\release\DubSync.Desktop.exe` e atualiza o atalho da Área de Trabalho após publicação bem-sucedida. Para iniciar o scanner: `.\game_scanner\run.ps1` ou `python -m game_scanner`. O app e o scanner têm ciclos de execução separados.

### Arquitetura lógica

```mermaid
flowchart LR
  W[Desktop WPF] --> A[API Python local]
  B[Interface web embarcada] --> A
  A --> DB[(SQLite e arquivos em .data)]
  A --> C[Captura por vídeo ou tela]
  A --> D[Dublagem e TTS]
  A --> I[Integração e pacotes]
  S[Game Scanner] --> R[Relatório de evidências]
  R -. orienta .-> I
  I --> P[Adapter ou plugin do jogo]
```

## 3. Fase 0 — entrada, projetos e configuração

É a tela introdutória de **Projetos** e a fundação do app. O usuário cria ou abre o jogo em que vai trabalhar; todas as demais áreas usam o projeto ativo. O hub reúne ciclo de vida, escolha do projeto, retomada de trabalho e acesso às propriedades. Há estados para projeto ativo/arquivado, além de abertura e restauração. No Desktop, os painéis usam AvalonDock e presets de layout; preferências incluem tamanho/escala de fonte, janela/monitor, página ativa, modo de captura, layout e valores de zoom da linha do tempo.

**Propriedades do projeto:** a UI resume progresso geral e por vídeo/bloco, revisão de legendas, personagens, dublagens/takes e consumo de disco. Porcentagens precisam ser interpretadas pelo denominador exibido: conclusão de bloco, confirmação de fala e take aprovado são métricas diferentes. A parte de armazenamento distingue volume onde o projeto está, espaço dos vídeos e espaço dos áudios de dublagem.

**Modelo de partes:** a lista “Vídeos analisados neste projeto” inclui vídeos locais/YouTube e pode incluir análises de Captura Real. Cada parte tem suas próprias sessões e blocos; selecionar uma parte deve carregar seu contexto. O projeto continua sendo o jogo inteiro. Uma parte pode ser removida com confirmação explícita, com preservação das demais partes e dos dados que não lhe pertencem.

**Contratos:** `projects/service.py` e `projects/storage.py` tratam o domínio; `ProjectHubView`, `ProjectPropertiesView` e `ProjectExplorerView` são entradas Desktop. A API oferece `/api/projects`, detalhes, resumo, vídeos/partes, criação, atualização, arquivamento, restauração e status. Antes de alterar nomes de rotas, consultar `app/main.py`.

## 4. Fase 1 — extração, captura e revisão de falas

### 4.1 Captura a partir de vídeo

As fontes atuais são **arquivo local** e **YouTube**. O usuário escolhe uma parte, define início e duração de bloco, idioma e regiões de leitura (ROIs), prepara o arquivo e processa blocos. O pipeline obtém quadros, aplica ROI, detecta mudanças e estabilidade da legenda, executa OCR, agrupa a presença da fala em um evento e guarda texto, tempo e evidências visuais. A linha do tempo permite selecionar, revisar e editar eventos. A prévia do vídeo e o playhead precisam refletir a mesma parte e posição.

YouTube usa `yt-dlp`; downloads podem exigir autenticação pela conta do usuário no navegador. O app pode ler cookies locais do navegador escolhido durante o download; não deve pedir senha nem exportar cookies. Falha de acesso ao vídeo não comprova erro de OCR. Arquivo local evita a etapa de download. FFmpeg/ffprobe são usados para mídia; verificar caminhos e dependências antes de diagnosticar falha de análise.

Os eventos podem ser confirmados, corrigidos e vinculados a personagens; revisões e evidências ficam persistidas. Há pausa/retomada por bloco, indicação de progresso e análise fina onde aplicável. A lógica de deduplicação deve impedir que uma legenda estática visível por vários segundos gere eventos consecutivos idênticos, sem proibir que a mesma frase volte mais tarde no jogo.

**Tempo:** vídeo possui tempo da mídia; captura de tela possui instante real de observação. Não inferir que um catálogo extraído dos arquivos do jogo tenha timestamps de gameplay. O schema e os contratos devem preservar a origem temporal.

### 4.2 Captura Real — fonte independente

É a coleta de falas diretamente da tela/janela do jogo. No Windows, o Desktop usa Windows Graphics Capture para obter frames e o serviço Python para ROI, mudança de imagem e OCR. É uma **fonte independente** de vídeo, mas salva falas no mesmo projeto e na mesma base de dados. O usuário define molduras de legenda e, se necessário, uma moldura separada para o nome do personagem; arrasta e redimensiona com o mouse sobre o jogo. Coordenadas são apoio, não substituto da manipulação visual.

O fluxo de UI inclui: iniciar captura/posicionar área, mostrar/editar molduras, iniciar/pausar/retomar/encerrar OCR, modo compacto, monitor compacto e exibição das falas detectadas. Opções de transparência, tempo em tela, confirmação manual/automática e indicação de personagem fazem parte desta experiência. A toolbar compacta deve continuar visível quando a janela principal é ocultada para jogar. O monitor mostra frames, consultas OCR, falas e métricas. Confirme no build ativo o comportamento de cada botão antes de afirmar que funciona.

Uma nova análise de Captura Real deve aparecer na lista de partes do projeto, com índice/horário e sequência revisável na linha do tempo. A captura pode fornecer horário de observação e texto; um **ID interno do jogo** só existe se uma integração específica o fornecer. OCR sozinho não descobre esse ID. A confirmação/correção pode ocorrer durante a execução; não deixar o overlay impedir a visualização da legenda original.

Os perfis de desempenho separam captura de quadros e frequência de análise (Eco, Balanceado, Alta precisão). A análise é acionada por mudança/estabilização da ROI para evitar OCR repetido em conteúdo estático. A calibração de ROI por IA é opcional, depende de chave/modelo configurados e pede autorização antes de enviar frames.

### 4.3 Entidades produzidas e revisão

| Entidade | Significado |
|---|---|
| `ProjectVideoRecord`/parte | Fonte ou análise dentro do projeto. |
| `SessionRecord` | Execução de análise, bloco e checkpoint/status. |
| `EventRecord` | Ocorrência visual detectada, com texto/tempo/evidência. |
| `DialogueLine` | Fala canônica editável usada adiante na dublagem. |
| `DialogueOccurrence` | Instância contextual de uma fala, inclusive trigger, cena ou rota quando conhecidos. |
| `CaptureLink` | Relação entre evento visual e fala/ocorrência. |
| `DubbingCharacter`/`RoiCharacterRecord` | Personagem de dublagem e identificação visual por ROI; não excluir personagem de dublagem se há legendas vinculadas. |

Uma linha do tempo pode mostrar falas detectadas próximas, mas espaçamento visual de 1 segundo não transforma dois eventos distintos em um único evento nem cria um timestamp de jogo. Revisão precisa manter rastreabilidade: texto OCR original, texto corrigido, estado, fonte e evidência. Ao tentar excluir personagem, a UI deve indicar em quais vídeos/blocos há falas vinculadas e suas quantidades.

## 5. Fase 2 — dublagem, personagens e takes

A tela **Dublagem** trabalha sobre as falas revisadas do projeto selecionado. No Windows, ela roda por WebView2 dentro da janela WPF e chama a mesma API local. Os passos são:

1. Escolher ou corrigir a fala, o texto para dublar e o personagem.
2. Configurar o perfil de voz e, quando aplicável, referências de voz por personagem.
3. Gerar um take individual ou enviar falas elegíveis para a fila/lote de TTS.
4. Ouvir e revisar cada versão, comparar duração/qualidade, aprovar ou rejeitar.
5. Exportar/empacotar apenas takes aprovados e vinculados corretamente ao destino.

`source_text` e `dub_text` têm propósitos diferentes: preservar o texto encontrado e permitir uma redação adequada para a voz. `line_id`, `occurrence_id` e `take_id` não são intercambiáveis. Um personagem pode ter um perfil de voz, mas a qualidade e elegibilidade são avaliadas **por take**. O provider padrão configurável é o **OmniVoice local**; a fila e a geração precisam do serviço correspondente e de seus modelos. O app tem monitor para esse container local, mas saúde do container não prova qualidade do áudio.

Os masters são gravados na árvore `.data/projects/<slug>/dubbing/audio`. A configuração atual em `app/settings.py` aponta `flac_24khz_mono` como formato mestre padrão, embora dados antigos possam conter WAV. A integração deriva OGG/WAV em `.data/runtime_audio_cache` para o pacote, sem sobrescrever o mestre. Não presumir que todos os takes históricos estejam em FLAC. Os áudios originais do jogo, os masters produzidos pelo DubSync e os arquivos do pacote de mod são conjuntos separados.

Endpoints e serviços principais estão em `dubbing/api.py` e `dubbing/service.py`: overview, lines, characters, voice profiles, references, takes, batch, queue, review, audio, export, runtime-manifest e provider. Antes de gerar em massa, verificar confirmação das falas, associação de personagem, autorização/estado do provider, espaço em disco e destino do áudio.

## 6. Fase 3 — integração ao jogo e publicação

Esta fase transforma takes aprovados em um pacote acionável por **eventos reais do jogo**. O perfil do jogo registra título/build/plataforma e adapter/plugin; o usuário cria mapeamentos entre uma ocorrência (e seu take) e um gatilho do runtime. O empacotador converte áudio, gera manifesto e registra hashes/versões. Implantação e teste têm estado próprio; pacote antigo pode ficar obsoleto quando um mapeamento ou take muda.

**Fluxo desejado:** `evento de início de fala -> ID/condição do jogo -> ocorrência do DubSync -> take aprovado -> arquivo do pacote -> reprodução -> evento de fim/interrupção`. Identificar *qual* fala tocar e *quando* iniciar/parar são problemas distintos. OCR pode ajudar a comparar texto, mas um ID interno estável é preferido para evitar dublagem errada quando a frase se repete. Texto igual pode existir em cenas/rotas diferentes; fallback por texto só é seguro se o candidato for único e validado.

O serviço em `integration/service.py` oferece perfil, registro/vínculo de plugin, mapeamento, conversão de áudio, pacote e testes. `integration/api.py` expõe `/profile`, `/plugins`, `/bindings`, `/mapping`, `/packages`, `/test-runs` e `/runtime/events` sob o prefixo de integração. Há áreas de configuração e diagnóstico; plugin genérico não deve ser confundido com compatibilidade de qualquer jogo.

### Piloto REPLACED: fatos e limites

O histórico de inspeção encontrou **Unity IL2CPP, Articy e FMOD** na instalação estudada. Componentes candidatos incluem `Articy.Replaced.DialogueFragment` (`mSpeaker`, `mText`, `mExternalId`, `mShortId`) e `SadCatStudios.Dialogs.SubtitlesManager` (`InitLine`, `ReleaseLine`). Isso orientou o plugin BepInEx IL2CPP em `integration/plugins/replaced-articy/runtime/`. O plugin atual declara hooks de início/fim, resolução por gatilho salvo e, quando único, fallback por texto exato; converte/usa OGG no runtime FMOD do jogo. Consulte o README desse plugin para instalação, logs e rollback.

O handoff histórico de 07/10/2026 registrou callbacks reais e três falas acionando OGG por um **reprodutor externo**; o próprio relatório marcou o gate de dez falas como incompleto. O código do plugin evoluiu depois desse registro e descreve reprodução por FMOD, mas **esta elaboração não executou o jogo nem revalidou áudio/mixagem no build atual**. Não transformar a documentação do plugin em prova de um teste atual.

Em trabalho anterior, um importador de roteiro interno (`scripts/import_replaced_dialogues.py`) extraiu textos de arquivos do REPLACED e criou uma parte de catálogo no projeto. A contagem histórica foi 2.164 chaves de diálogo não vazias, das quais 2.143 tinham texto pt-BR. Esses números são de uma execução anterior e devem ser consultados de novo no banco/instalação atual. As entradas desse catálogo têm **ordem/índice sintéticos**, não horário real de gameplay; ID Articy é apenas candidato a gatilho até ser confirmado no runtime para a fala correta.

### Critérios de validação por jogo

- Confirmar build e arquivos do jogo instalado antes de instalar/atualizar adapter.
- Provar callback de início e fim com logs e uma fala visível correspondente.
- Provar identidade do gatilho em mais de uma ocorrência/sessão; não confiar em match textual ambíguo.
- Testar take correto, volume/mixagem, interrupção, pausa e troca de cena no jogo real.
- Registrar versão do pacote, hashes e caminho de rollback; manter masters aprovados intactos.

## 7. Game Scanner — análise do jogo em oito consultas/camadas

O Game Scanner responde **como abordar um jogo antes de criar a integração**. Sua UI Tkinter escolhe pasta ou executável, inventaria arquivos de forma limitada, lê assinaturas/versões PE sem executar o jogo e gera evidências, confiança e recomendação. A observação opcional conecta ao processo já aberto, registra janela/PID/módulos quando permitido e usa captura MSS + PaddleOCR para ver texto na tela. A observação visual continua separada do scan estático e não prova callbacks internos.

| Nº | Consulta/camada | Pergunta central | Exemplos de evidência e consequência |
|---|---|---|---|
| 1 | **Engine** | Qual motor executa o jogo? | Unity, Unreal, Godot ou proprietário por diretórios, DLLs e artefatos. Orienta a família de adapter. |
| 2 | **Build / runtime** | Qual versão, backend e arquitetura estão presentes? | Unity Mono/IL2CPP, Unreal, x64, metadados PE e build. Determina compatibilidade técnica; versão de arquivo não é necessariamente versão comercial. |
| 3 | **Diálogo / narrativa** | Como as falas são representadas e identificadas? | Articy, Ink, Yarn, tabelas, classes, speaker, IDs estáveis, rotas e condições. Ajuda a mapear ocorrência para evento. |
| 4 | **Legendas / localização** | Onde o jogo guarda e mostra texto? | Arquivos de idioma, tabelas, managers de subtítulo, callbacks e idioma ativo. Diferencia arquivo de texto de fala efetivamente exibida. |
| 5 | **Áudio** | O jogo tem voz e qual middleware/fluxo a reproduz? | FMOD, Wwise, bancos, eventos, buses, áudio nativo e formatos. Encontrar banco não comprova que ele contém fala dublada pronta. |
| 6 | **Eventos / runtime** | Existe momento observável de começo/fim/interrupção da fala? | Callbacks, managers, estado de cena, pause/skip. Necessário para sincronismo real. |
| 7 | **Modding / injeção** | Há caminho seguro e compatível para adapter/plugin? | BepInEx, MelonLoader, extensibilidade, ponte local e logs. Nome de loader detectado é hipótese, não instalação validada. |
| 8 | **Fallback visual** | Se não houver integração interna viável, como coletar/acionar visualmente? | ROI, OCR, mudança de pixels, captura de janela/monitor. Menos determinístico; exige teste de latência e falsos positivos. |

O relatório deve distinguir **detectado, provável, não confirmado, não encontrado e não aplicável**, com arquivo/assinatura que sustenta o achado. Recomendações possíveis no código incluem adapter específico, genérico Unity/Unreal, híbrido runtime ou visual. Todas são candidatas até validação no jogo. O scanner não deve escrever no diretório do jogo durante o diagnóstico. Histórico e JSON exportado ficam em `.data/game_scanner/`; observações visuais em `.data/game_scanner/runtime/OBS_*/observation.json`.

Exemplo de interpretação: achar `fmodstudio.dll` e `.bank` sustenta “FMOD presente”; não responde qual fala está no banco, qual ID a dispara ou se é permitido substituir a voz. Para isso, é preciso correlacionar evidência de camadas 3–6 e validar um callback real. O caso REPLACED é uma referência de piloto, não um perfil que o scanner deve atribuir automaticamente a qualquer pasta.

## 8. Contratos de dados e continuidade

| Grupo | Entidades/campos essenciais | Por que preservar |
|---|---|---|
| Projeto | `projects`, `project_videos` | Escopo por jogo e sequência das partes. |
| Captura | `capture_sessions`, `dialogue_events`, evidências, ROI | Retomada, texto original e prova visual. |
| Catálogo | `dialogue_lines`, `dialogue_occurrences`, `capture_links` | Fala estável separada de cada ocorrência. |
| Personagens | `characters`, perfis/referências de voz | Associação e consistência da voz. |
| Dublagem | `tts_jobs`, `audio_takes`, estados de revisão | Histórico de versões e aprovação. |
| Integração | perfil, plugin/binding, mappings, packages, test runs, runtime events | Reprodução correta e reversibilidade. |
| Análise de áudio do jogo | `game_audio_scan_runs`, `game_audio_assets`, `game_audio_streams`, `game_audio_rel_records`, `game_audio_dialogue_links` | Inventário e candidatos de vínculo entre arquivo/stream e ocorrência; não representa take aprovado nem comprova dublagem pronta. |

Campos de ocorrência para runtime incluem `runtime_trigger_type`, `runtime_trigger_id`, `scene_id`, `route_id` e `condition_json`. A existência de coluna não significa que seus valores estejam preenchidos ou validados. As migrações estão em `database/store.py`; inspecionar `PRAGMA user_version`, `schema_migrations` e modelo efetivo antes de criar outra. Fazer cópia verificada do banco antes de migração de dados, especialmente com o serviço e Desktop fechados.

O schema também possui `game_builds`, `dubbing_scenes`, `dubbing_routes`, `scene_edges`, `capture_traversals`, `voice_design_candidates` e `interpretation_presets`. Eles suportam build/cenário narrativo, desenho de voz e interpretação; sua presença não significa que cada fluxo tenha uma UI completa no Desktop. A análise de arquivos de áudio do jogo é distinta do **Game Scanner de oito camadas**: a primeira guarda assets/streams e possíveis relações com falas; o segundo produz diagnóstico técnico para decidir a estratégia de integração.

Datas de captura, tempos de mídia e índices de catálogo precisam permanecer distinguíveis. Captura Real pode produzir índice sequencial e data/hora; vídeo tem tempo da parte/bloco; importação estática pode ter somente ordem do roteiro. A ausência de timestamp real deve ser explícita na UI e exportação.

## 9. Operação, validação e pontos que ainda requerem prova

**Teste funcional de ponta a ponta sugerido:** abrir projeto no app Windows; adicionar uma parte de vídeo ou captura real; produzir duas falas distintas e uma repetição tardia; revisar/confirmar; vincular personagem; gerar um take curto; ouvir/aprovar; mapear a ocorrência; gerar pacote; observar o evento em jogo e checar áudio/encerramento. Validar separadamente persistência após fechar/abrir app. Para scanner, usar uma instalação de teste, inspecionar as oito evidências e exportar JSON; só então testar a hipótese de adapter no jogo.

O estado do repositório nesta elaboração tinha muitas alterações locais preexistentes, inclusive nos arquivos de captura e Desktop. Esta documentação **não** compila, publica nem testa o executável. Antes de uma nova IA alterar código: consultar `git status`, não descartar trabalho local, ler os READMEs atuais, confirmar a API/versão do banco e testar o executável publicado que o usuário realmente abre. Não inferir que passar em teste de API comprova overlay, áudio ou sincronismo dentro do jogo.

Pendências e limites relevantes:

- Captura Real precisa de validação visual em DPI/múltiplos monitores e de medição em gameplay real, conforme `desktop/README.md`.
- Scanner estático e OCR de observação não fornecem ID/callback automaticamente.
- A área genérica “Hora da Jogatina” permanece distinta do plugin específico do REPLACED.
- Dependência do provedor TTS, FFmpeg, OCR e acesso à fonte podem impedir uma etapa sem invalidar as outras.
- Métricas de progresso e contagens do banco mudam com uso; não transportar números históricos como estado atual.

## 10. Roteiro de leitura para a próxima IA

1. `README.md` e `desktop/README.md` para iniciar e entender a interface atual.
2. Este documento e `docs/DubSync_Documento_Mestre_Contexto_Handoff.md` para histórico detalhado. O mestre antigo contém afirmações de 07/10/2026 que podem estar superadas, em especial formato de áudio, Captura Real e piloto de integração.
3. `database/models.py` e `database/store.py` para schema/migrações; `projects/`, `capture/`, `events/`, `dubbing/`, `integration/` para cada domínio.
4. `desktop/DubSync.Desktop/MainWindow.xaml(.cs)` e `Views/` para navegação e cards reais do Windows.
5. `game_scanner/README.md`, `game_scanner/docs/DubSync_Game_Scanner_Diagnosticos_8_Camadas.md`, `game_scanner/core/scanner.py` e `game_scanner/detectors/` para as oito consultas.
6. `integration/plugins/replaced-articy/runtime/README.md` e relatórios do piloto antes de mexer no jogo ou prometer compatibilidade.

**Regra de handoff:** ao relatar qualquer avanço, declarar separadamente o que foi encontrado no código, o que foi observado em execução, o que foi validado no jogo e o que segue como hipótese/plano. Preservar dados e deixar a próxima ação reproduzível.
