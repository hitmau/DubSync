# DubSync Teardown PTBR

Mod global local preparado para o Steam Workshop.

## Conteúdo

- `data/texts/strings_spanish.str`: tabela PT-BR do jogo base no slot 2, que o jogo chama de Espanhol.
- `dlcs/folkrace/data/texts/strings_spanish.str`: tabela PT-BR do Folkrace, incluída para teste de substituição de conteúdo da DLC.
- `main.lua`: carrega o slot PT-BR quando o mod global está ativo durante o jogo.
- `info.txt`: nome, autor e descrição usados pelo Mod Manager.
- `preview.jpg`: capa horizontal 960x540 sem logo oficial, com “TEARDOWN” em texto e “Tradução Pt-Br”.

Não há `main.xml`: o objetivo é funcionar como mod global, sem criar um mapa/nível separado.

## Instalar como mod local

Copie esta pasta para `%USERPROFILE%\Documents\Teardown\mods\DubSync Teardown PTBR`. Abra o Teardown pela Steam, entre em **Jogar > Mods > Local Files**, habilite o mod e selecione o terceiro idioma da lista. A tabela substitui o slot chamado Espanhol por PT-BR.

## Publicar na Oficina

No Mod Manager, selecione o mod em **Local Files** e clique **Publish**. O jogo lê `info.txt` e `preview.jpg`. Para atualizar depois, selecione o mesmo item publicado e use **Publish update**.

## Validação local

- Em 01/11/2026, o mod foi ativado no Teardown e a tabela base apareceu em português ao entrar em um mapa do Sandbox.
- A preferência do jogo usa o slot 2 (Espanhol), e `main.lua` chama `LoadLanguageTable(2)` para usar a tabela PT-BR desse slot.
- A tabela da DLC Folkrace está incluída, mas ainda não foi validada dentro da DLC.
- A publicação na Steam Workshop ainda está pendente.
