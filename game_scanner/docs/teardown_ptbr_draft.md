# Teardown: tradução PT-BR local

Em 31/10/2026, a tradução automática de inglês para português brasileiro foi instalada no jogo local. O Teardown oferece IDs fixos de idioma; o ID 2, antes espanhol, foi usado para PT-BR. O menu **Game > Language** exibe **Português (Brasil)** depois que esse idioma é carregado. O idioma fica salvo como `<language value="2"/>` em `%LOCALAPPDATA%\Teardown\options.xml`.

## Arquivos

- Jogo base: `C:\Program Files (x86)\Steam\steamapps\common\Teardown\data\texts\strings_spanish.str` — 4.130 entradas, mesmas chaves e variáveis do inglês.
- Folkrace: `C:\Program Files (x86)\Steam\steamapps\common\Teardown\dlcs\folkrace\data\texts\strings_spanish.str` — 713 entradas, mesmas chaves e variáveis do inglês.
- Rótulo da opção: `C:\Program Files (x86)\Steam\steamapps\common\Teardown\data\ui\components\game_options_logic.lua`.
- Arquivos originais preservados em `.data\game_scanner\ptbr_backups`.
- Tradução gerada e validações em `.data\game_scanner\ptbr_base` e `.data\game_scanner\ptbr_folkrace`.
- Gerador: `game_scanner\tools\translate_teardown.py`.

## Restaurar o espanhol original

Feche o Teardown e copie os três arquivos originais da pasta `.data\game_scanner\ptbr_backups` para os destinos acima. Para o menu, use `game_options_logic.original.lua`. O save não precisa ser apagado.

## Limites conhecidos

A tradução é automática, com correções manuais dos rótulos principais. Textos desenhados diretamente em cenários, imagens, vídeos, mods e outras DLCs podem continuar em inglês. Uma atualização pela Steam pode sobrescrever os três arquivos modificados. Para recarregar correções feitas durante uma sessão, troque temporariamente para outro idioma e volte a **Português (Brasil)**, ou reinicie o jogo depois de salvar.
