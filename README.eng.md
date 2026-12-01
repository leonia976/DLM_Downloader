# 🎬 DLM Downloader 🎬

A modern, fast, and intuitive desktop video downloader developed in C# (.NET 10) based on **yt-dlp**, **FFmpeg**, and **Deno**. It allows you to easily download video and audio from hundreds of supported websites through a simple and clean graphical interface.

## ⚑ GUI Language

Currently in Italian with a few lines in English, though translating the text directly in the code is very easy.

## ✨ Main Features

* **yt-dlp + Deno-based:** Leverages `yt-dlp` alongside the Deno runtime to automatically solve web players' JavaScript challenges and ensure maximum compatibility with YouTube and hundreds of other platforms.
* **Modern .NET 10 Architecture:** Developed with the latest features of C# and .NET 10 to deliver high performance and responsiveness.
* **Intuitive Graphical Interface:** No need to remember complex terminal commands—just paste the link, choose the options, and start the download.
* **Choice of Format and Quality:** Easily select your preferred video and audio resolution, or extract just the audio track.
* **Download:** Supports single, multiple, or playlist links (Batch/Multiple or Playlist mode), allowing you to easily keep or delete specific links from the queue.
* **Subtitle Selection:** Easily select the subtitles to download (which you can later mux using tools like MKVToolNix).
* **History:** Links are saved to a text file (`history_link.txt`) and stored in the history section, allowing you to save, reactivate, test, and delete them.
* **Extra:** Includes *Download Activity*, a calendar view that tracks everything you download.

## 📸 Screenshots
<img width="1169" height="930" alt="724526678-f601fd8f-6065-4ce2-950e-22e7005cb7d4" src="https://github.com/user-attachments/assets/fb56ec2e-6a53-4fa4-8742-d13da221b3ff" />
<img width="1169" height="927" alt="724526667-1580c073-4279-465b-a2e9-fcdb3b966d68" src="https://github.com/user-attachments/assets/4611547b-6e13-4e49-b366-30acabe81f69" />
<img width="1171" height="927" alt="724526652-8d02c9cb-5689-4ba8-b5de-2483b7337f07" src="https://github.com/user-attachments/assets/0256d84e-af87-4263-b671-c22306faa586" />



## 🚀 How to Get Started

### Option 1: Download the pre-compiled version (Recommended)
1. Go to the **Releases** section of the repository.
2. Download the latest `archive.zip` for Windows.
3. Extract the folder and start `DLM_Downloader.exe`.
4. Click on the **Binari** button to download all required files.
5. Paste your link and start downloading.

### Option 2: Compile from source code
1. Clone or download the source code from this repository.
2. Open the solution in Visual Studio and build the project.

## 📋 Prerequisites

* **.NET 10 SDK**
* **yt-dlp** (`yt-dlp.exe`)
* **Deno** (`deno.exe`, used by `yt-dlp` as a JavaScript runtime for extracting protected streams)
* **FFmpeg** (`ffmpeg.exe`, required to properly merge high-resolution video and audio tracks)

> **Note:** Make sure `yt-dlp.exe`, `deno.exe`, and `ffmpeg.exe` are placed inside the `bin` folder in the root directory of the executable.

## 🛠️ Technologies Used

* **Language & Framework:** C# / .NET 10
* **GUI:** C# WPF
* **Core Engines:** yt-dlp, Deno (JavaScript Runtime), FFmpeg
* **IDE:** Visual Studio 2026

## ⚠️ Disclaimer

This software is intended for personal and educational use only.

---
*by The Lions*
