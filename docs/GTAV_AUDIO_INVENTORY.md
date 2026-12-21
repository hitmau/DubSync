# Inventário de áudio do GTA V Enhanced

O inventário fica no banco local `Dupsync/.data/dubsync.sqlite3`. Ele registra os arquivos físicos, os bancos AWC que puderam ser lidos, os streams identificados e os vínculos com ocorrências do catálogo quando há evidência. Áudio bruto não é copiado para o disco.

## Consulta rápida

No PowerShell, a partir da pasta `Dupsync`:

```powershell
.venv\Scripts\python.exe scripts\inventory_gtav_audio.py summary
.venv\Scripts\python.exe scripts\inventory_gtav_audio.py search pro.awc
.venv\Scripts\python.exe scripts\inventory_gtav_audio.py search "Abaixem a porra da cabeça"
.venv\Scripts\python.exe scripts\inventory_gtav_audio.py search 124C4058
```

`summary` mostra o inventário mais recente. `search` encontra caminhos, hashes, IDs de stream, textos em inglês/português e ocorrências associadas. A busca retorna no máximo 100 resultados por categoria.

Para refazer o inventário completo — arquivos físicos, RPFs aninhados e AWC — use o orquestrador:

```powershell
.\scripts\inventory_gtav_audio_recursive.ps1
```

Ele usa o leitor local em `work/gta-v-subtitles/inspect.ps1`, grava os resultados no SQLite e remove os CSVs temporários após a importação bem-sucedida. Hashes de pacotes físicos inalterados são reutilizados quando tamanho e data de modificação coincidem.

Para atualizar somente os metadados `.rel` sem varrer novamente os bancos AWC:

```powershell
.\scripts\inventory_gtav_rel_details.ps1
```

## Tabelas

- `game_audio_scan_runs`: execução, raiz, horário, estado e resumo.
- `game_audio_assets`: pacotes físicos e membros de áudio/metadados, caminho, tamanho, SHA-256, criptografia e resultado da leitura.
- `game_audio_streams`: ID, banco, índice, codec, taxa de amostragem, duração e tags do stream AWC.
- `game_audio_rel_records`: entradas REL decodificadas, hashes de som/container/arquivo e referências entre sons.
- `game_audio_dialogue_links`: associação entre ocorrência do catálogo e ativo/stream, com método, confiança e evidência.
- `dialogue_lines` e `dialogue_occurrences`: catálogo de fala e ocorrência já existente do projeto.

Exemplo SQL para localizar um stream pelo ID:

```sql
SELECT a.relative_path, s.stream_id, s.duration_ms, s.codec
FROM game_audio_streams AS s
JOIN game_audio_assets AS a ON a.asset_id = s.asset_id
WHERE s.stream_id = '124C4058';
```

## Cobertura desta varredura

A varredura `GAS_1FA7F65B9D2C2FDB1A50` registrou 181 pacotes físicos `.rpf` (103.035.691.728 bytes), 5.228 RPFs aninhados, 7.813 bancos AWC, 266.571 streams e 275 arquivos `.rel` de áudio. Os `.rel` foram decodificados e renderam 508.276 entradas; 8.574 entradas de som simples referenciam um ID de stream AWC por igualdade exata de hash, com 3.012 hashes distintos. Os bancos incluem 55 AWC dos dois pacotes de mod abertos. Todos os pacotes físicos receberam SHA-256; não há hash repetido entre eles. Há 16 vínculos entre ocorrências e áudio no catálogo: 14 referências já identificadas e 2 ativos de cena confirmados em reprodução. O banco também registra 2 arquivos `.awc` sob `common/shaders/fxdb` sem estrutura AWC reconhecida, com caminho e mensagem de análise.

O catálogo existente tem 113.609 falas/ocorrências e 4.527 takes; esses totais não foram alterados. Os 8.574 pares REL→AWC são referências de arquivo de áudio, não prova de qual personagem ou legenda usa cada variante. Somente 16 ocorrências continuam vinculadas no catálogo por evidência direta, conforme descrito acima. O status geral do inventário é `partial` por dois arquivos `.awc` de shader sem estrutura legível; os 275 `.rel` foram decodificados sem erro. Nenhum WAV foi extraído.

O processamento guarda hashes e metadados, não WAVs. Antes de uma futura atualização de esquema é criada uma cópia de segurança do SQLite em `.data/backups`.
