# 🎬 DLM Downloader 🎬

Un downloader video desktop moderno, veloce e intuitivo sviluppato in **C# (.NET 10)** basato su **yt-dlp**, **FFmpeg** e **Deno**. Permette di scaricare facilmente video e audio da centinaia di siti web supportati attraverso un'interfaccia grafica semplice e pulita.

# ⚑ Lingua GUI
in italiano e qualche riga in inglese, ma tradurre il testo nel codice è davvero molto facile

## ✨ Caratteristiche principali
- **Basato su yt-dlp + Deno:** Sfrutta `yt-dlp` affiancato dal runtime **Deno** per risolvere automaticamente le sfide JavaScript dei player web e garantire la massima compatibilità con YouTube e centinaia di altre piattaforme.
- **Architettura moderna .NET 10:** Sviluppato con le ultime funzionalità di C# e .NET 10 per offrire prestazioni elevate e reattività.
- **Interfaccia grafica intuitiva:** Nessun bisogno di ricordare complessi comandi da terminale: incolla il link, scegli le opzioni e avvia il download.
- **Scelta di formato e qualità:** Permette di selezionare facilmente la risoluzione video e audio preferita o estrarre solo la traccia audio.
- **Download:** Permette di scaricare link Singoli, multipli o link playlist
- (Modalità Batch/Multipli o Playlist), permette di scegliere che link tenere e che link cancellare dalla lista.
- **Scelta Sottotitoli:** Permette di selezionare facilmente i sottotitoli da scaricare per includerli poi magari con:
[MKVToolNix](https://mkvtoolnix.download/downloads.html) .
- **Cronologia:** i link verranno salvati su file di testo (cronologia_link.txt) e memorizzati nella sezione cronologia, permettendo oltre di memorizzarli, di
-  riattivarli, testarli e cancellarli.
- **Extra:** Attività download (un calendario che memorizza tutto ciò che scarichi)
- Sniffer (per provare a catturare flussi video da siti dove yt-dlp non arriva)
trumenti come yt-dlp funzionano tramite "estrattori" specifici: se il sito web è nella lista dei siti supportati (oltre un migliaio), il download parte subito. -tuttavia, molti siti di informazione, piattaforme didattiche o altri portali usano player generici non supportati direttamente.
lo sniffer aggira il problema intercettando il flusso video reale (solitamente file .m3u8, .mpd o .mp4) mentre la pagina viene caricata, permettendoti di scaricarlo anche quando yt-dlp restituisce errore.

## 📸 Screenshot
<img width="1173" height="932" alt="Screenshot_1" src="https://github.com/user-attachments/assets/9264aef9-b670-4825-ae46-fac5ae1f8693" />
<img width="1169" height="927" alt="Screenshot_2" src="https://github.com/user-attachments/assets/1580c073-4279-465b-a2e9-fcdb3b966d68" />
<img width="1171" height="927" alt="Screenshot_3" src="https://github.com/user-attachments/assets/8d02c9cb-5689-4ba8-b5de-2483b7337f07" />


## 🚀 Come iniziare

### Opzione 1: Scarica la versione già compilata (Consigliato)
1. Vai nella sezione [**Releases**](https://github.com/leonia976/DLM_Downloader/releases/tag/DLM_Downloader) del repository.
2. Scarica l'ultimo archivio `.zip` per Windows.
3. Estrai la cartella e avvia `DLM_Downloader.exe`.
4. Clicca sul bottone Binari per scaricare tutti i file.
5. Incolla il link e scarica
   
### Opzione 2: Compila dal codice sorgente
[Scarica il sorgente](https://github.com/leonia976/DLM_Downloader/archive/refs/tags/DLM_Downloader.zip)

#### Prerequisiti
- [.NET 10 SDK](https://dotnet.microsoft.com/it-it/download/dotnet/10.0)
- [yt-dlp](https://github.com/yt-dlp/yt-dlp) (`yt-dlp.exe`)
- [Deno](https://github.com/denoland/deno) (`deno.exe`, utilizzato da `yt-dlp` come runtime JavaScript per l'estrazione dei flussi protetti)
- [FFmpeg](https://ffmpeg.org/download.html) (`ffmpeg.exe`, necessario per unire correttamente le tracce video e audio ad alta risoluzione)

*(Nota: assicurati che `yt-dlp.exe`, `deno.exe` e `ffmpeg.exe` si trovino nella cartella bin nella root dell'eseguibile).*

## 🛠️ Tecnologie utilizzate
- **C# / .NET 10**
- **yt-dlp**
- **Deno** (JavaScript Runtime)
- **FFmpeg**

## 🛠️ IDE usato
[Visual Studio 2026](https://visualstudio.microsoft.com/it/downloads/)

## 🗔 Gui 
**C# WPF**

## ⚠️ Avvertenze (Disclaimer)
Questo software è destinato esclusivamente a uso personale ed educativo.

###### by Al leoni

