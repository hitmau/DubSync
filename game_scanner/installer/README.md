# Instalador Teardown PT-BR

O instalador gera um único executável Windows com a tradução embutida. Ele procura bibliotecas Steam, pede `teardown.exe` quando não encontra o jogo, valida a versão dos catálogos e grava cópias para restauração em `.DubSync_PTBR_Backup` dentro da pasta do Teardown. Também seleciona o idioma 2 no perfil local do jogo.

## Gerar o executável local

O pacote de idioma é criado a partir da instalação local do Teardown e fica em `.data`, fora do Git. Execute `build_installer.ps1` depois de preparar `.data\game_scanner\installer_payload.zip`.

O arquivo final sai em `game_scanner\installer\dist\DubSync_Teardown_PTBR_Installer.exe`. Ele solicita elevação pelo UAC para gravar em `Program Files`. Feche o Teardown antes de instalar ou restaurar. A opção **Restaurar** devolve os arquivos guardados pelo instalador.

O executável local é destinado a esta instalação/versão do jogo. A validação dos catálogos impede que ele aplique os textos em uma versão com chaves incompatíveis. Uma atualização do Teardown pode exigir gerar novamente o pacote de idioma.
