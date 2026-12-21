# Tipografia da interface DubSync

Esta página define os tamanhos tipográficos compartilhados entre a interface Web e o cliente Windows. Telas novas devem usar estes papéis em vez de criar uma escala ou um conjunto de tamanhos independente.

## Auditoria e valores iniciais

A auditoria inicial percorreu as folhas CSS e os templates HTML da Web, o XAML e as atribuições dinâmicas C# do cliente Windows. Foram encontrados 578 usos tipográficos no Web, 300 atributos `FontSize` no XAML e 121 atribuições no C#: 999 ocorrências explícitas no total. O CSS tinha 26 valores numéricos diferentes; o XAML, 19; e o C#, 13. Tamanhos relativos e expressões responsivas também existiam e foram classificados pela função visual em vez de tratados como uma medida fixa.

Os valores médios abaixo foram calculados sobre 573 declarações numéricas CSS/HTML classificadas pelos seletores e componentes onde aparecem. Cinco declarações relativas ou calculadas não entraram nessa média. Os valores iniciais arredondam essas médias e elevam alguns papéis pequenos para melhorar a leitura.

| Papel | Média encontrada | Valor inicial | Usar em |
| --- | ---: | ---: | --- |
| `title` | 31,3 px (3 usos) | 31 px | Título principal de página ou janela |
| `panel_title` | 14,7 px (20 usos) | 15 px | Título de card, painel ou diálogo |
| `subtitle` | 13,4 px (9 usos) | 13 px | Subseção e agrupamento |
| `body` | 10,9 px (296 usos) | 12 px | Texto comum e conteúdo de leitura |
| `field` | 9,6 px (58 usos) | 11 px | Rótulos, campos e seletores |
| `button` | 9,4 px (73 usos) | 11 px | Botões, abas e navegação |
| `description` | 9,1 px (22 usos) | 10 px | Ajuda, explicações, notas e tooltips |
| `data` | 10,3 px (26 usos) | 11 px | Linhas, células, tabelas e listas |
| `metadata` | 9,3 px (50 usos) | 10 px | Status, contadores, horários auxiliares e legendas |
| `monospace` | 8,9 px (13 usos) | 10 px | Timecodes, códigos e valores técnicos |
| `icon` | 16,0 px (3 usos) | 16 px | Símbolos exibidos como texto; não altera SVG ou imagem |

Cada papel pode ser configurado entre 7 e 48 px em **Configurações → Aparência → Tipografia em todo o aplicativo**. Os valores ficam no armazenamento local compartilhado e são aplicados também ao Windows. Zoom e dimensões dos painéis são independentes.

O **Padrão do DubSync** usa os valores iniciais da tabela e não pode ser editado ou excluído. A tela Web permite criar até 20 perfis; cada um guarda um nome e os onze tamanhos. Selecionar ou restaurar um perfil altera os campos e a prévia; **Salvar configurações** aplica a escolha. Salvar, atualizar ou excluir um perfil persiste imediatamente os perfis e os tamanhos atuais no objeto `appearance` da API. O perfil ativo é identificado por `appearance.font_profile_id` (`default`, `custom` ou o ID do perfil salvo).

## Web

Carregue `typography.css` e `typography.js` nas páginas DubSync. O script lê `appearance.font_sizes` da API e publica variáveis CSS como `--font-size-panel-title` e `--font-size-description`. Ele aplica a variável correspondente às declarações `font-size` e `font` existentes, inclusive regras responsivas, estilos inline e conteúdo criado depois da abertura da tela.

Em CSS novo, prefira usar a variável diretamente:

```css
.dialog-title { font-size: var(--font-size-panel-title); }
.help-text { font-size: var(--font-size-description); }
```

Quando a função de um seletor não for reconhecida pelo nome, informe o papel no elemento com `data-font-role="description"`. Os papéis aceitos são os nomes da tabela. Para texto desenhado em `canvas`, use `window.getDubSyncFontSize("metadata")` (ou o papel adequado) ao montar `context.font`; CSS não consegue alcançar o texto do canvas.

## Windows

O cliente WPF sincroniza o objeto `appearance.font_sizes` com a API e guarda uma cópia no perfil local do Windows. Controles e elementos carregados dinamicamente recebem o papel detectado pelo tipo do controle, nome, contexto e tamanho original. Uma tela pode declarar um papel explicitamente em `FrameworkElement.Tag`, por exemplo `Tag="font-role:description"`.

Ao criar componentes WPF, use a detecção semântica padrão para botões, campos, tabelas e listas. Marque explicitamente títulos e textos ambíguos com `font-role:<papel>` quando a hierarquia visual não deixar a função clara. Não use a escala de interface para corrigir o tamanho de um texto.

Todas as janelas opacas também usam `Display` para formatação de texto, `Fixed` para maior qualidade de texto estático, ClearType, arredondamento de layout e alinhamento a pixels do dispositivo. Janelas com transparência mantêm o modo de renderização automático para preservar a aparência dos overlays. Mantenha essas opções no estilo global de `Window` em `App.xaml`, em vez de configurar cada tela isoladamente. O aplicativo continua usando composição por software como compatibilidade com máquinas nas quais o WPF pode abrir uma superfície em branco.

## Mudança de papéis

Se surgir uma nova classe de texto, atualize a tabela, `FONT_SIZE_DEFAULTS` em `app/settings.py`, `FontSizeProfile` no Windows, os campos da tela de Aparência e os dois classificadores de papel (Web e WPF). Mantenha os limites de 7–48 px e teste a página de projetos e a tela principal depois da alteração.
