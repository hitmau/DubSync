# Teardown: textos fixos e tradução PT-BR

Análise local em 31/10/2026. Alvo observado: `teardown.exe`, PID 20964. A tela aberta era a lista de missões, com a missão **The car wash** selecionada. Os arquivos do jogo foram apenas lidos.

## Correspondência comprovada na tela

| Tela | Chave em `data/texts/strings_english.str` | Rascunho PT-BR |
| --- | --- | --- |
| Messages | `UI_BUTTON_MESSAGES` | Mensagens |
| Missions | `UI_BUTTON_MISSIONS` | Missões |
| Tools | `UI_BUTTON_TOOLS` | Ferramentas |
| VILLA GORDON | `LVL_TITLE_VILLA_GORDON_UPPERCASE` | VILA GORDON |
| Descrição da Villa Gordon | `LVL_DESC_VILLA_GORDON` | A casa do gerente do shopping e entusiasta das corridas Gordon Woo, de sua filha Freya e de sua noiva Enid Coumans. Uma mansão exclusiva com uma pista de corrida particular no quintal. |
| The car wash | `TITLE_THE_CAR_WASH` | Lavagem de carros |
| Descrição da missão | `DESC_THE_CAR_WASH` | Jogue pelo menos três carros caros de Gordon na água |
| View e-mail from: nome | `UI_BUTTON_VIEW_EMAIL` | Ver e-mail de: `{STRING}` |
| Play | `UI_BUTTON_PLAY` | Jogar |
| Exit | `UI_BUTTON_EXIT` | Sair |

## Cobertura encontrada

- Jogo base: 4.130 entradas no `strings_english.str`.
- DLC Folkrace instalado: 713 entradas no arquivo de idioma inglês.
- Mod de exemplo UI Showcase: 11 entradas.
- Catálogo de trabalho: `.data/game_scanner/reports/teardown_ptbr_catalog.csv`, com 4.854 linhas e 12 traduções iniciais para revisão.
- `data/messages.lua` associa as chaves de mensagens a remetentes. Há 208 textos `MSG_TXT_` mapeados nesse arquivo; são textos escritos, ainda não verificados como áudio falado.

## Exibição no jogo

A lista de idiomas e o carregamento pelo índice estão em `data/ui/components/game_options_logic.lua`. A API oficial `LoadLanguageTable(id)` documenta IDs 0 a 8, sem português: https://teardowngame.com/modding/api.html . Um arquivo `strings_portuguese.str` isolado não aparece como opção na interface atual. A forma de exibir PT-BR dentro do jogo ainda requer prova específica, preservando os arquivos originais: avaliar um pacote local reversível sobre um idioma existente ou uma sobreposição externa por OCR. O catálogo de traduções deve ser concluído e revisado antes da implantação.

Os textos desta tela são fixos e identificados por chave. O OCR serve para localizar a chave na tela e verificar o resultado; a fonte primária da tradução é o catálogo de arquivos `.str`.
