# DubSync Plugins (gerenciador de dublagens)

Aplicativo separado, publicado com `desktop/publish_plugin_manager.ps1` em
`artifacts/plugin-manager/DubSync.Plugins.exe` e oferecido no botão "Baixar gerenciador de plugins" (Integração › Publicação).

- Encontra jogos pelos manifestos da Steam e da Epic Games.
- Lê `catalog.json` (`dubsync-catalog/1`) de um repositório público do GitHub, endereço https ou pasta.
- Confere o SHA-256 do pacote e de cada arquivo, só troca áudio que já existe no jogo e guarda os originais em
  `_DubSync_originais`, com o mesmo registro usado pelo DubSync.
- O DubSync mantém uma pasta pronta para publicar em `.data/repositorio-dublagens` a cada pacote de vozes gerado.
- Verificação do núcleo: `dotnet run` em `DubSync.PluginManager.Checks`.
