# CallRecorder 開発引継ぎドキュメント (HANDOVER)

## 1. プロジェクト概要
Windows 11上で動作する、特定通話アプリ向けの自動録音＆Whisper配信常駐ツール。
仮想オーディオケーブル（VB-Cable等）を使わず、WindowsネイティブのWASAPI機能のみで「通話検知 → マイク＋アプリ音声の分離録音 → Whisperサーバーへの自動送信」を完結させる。

## 2. 開発・動作環境
- **OS:** Windows 11
- **IDE:** VSCode + C# Dev Kit（Visual Studio Community不使用）
- **ランタイム:** .NET 8 (または .NET 10) / `net8.0-windows` (`UseWindowsForms=true`, `AllowUnsafeBlocks=true`)
- **UI形態:** ウィンドウなしのタスクトレイ常駐アプリ（WinForms `ApplicationContext` + .NET Generic Host `BackgroundService`）
- **主要NuGetパッケージ:**
  - `NAudio` (マイク録音、リサンプリング、WAV書き出し)
  - `Microsoft.Extensions.Hosting` (DI、設定管理、バックグラウンドワーカー)
  - `Microsoft.Windows.CsWin32` (Process Loopback用のWin32/COM API自動生成)

## 3. アーキテクチャとディレクトリ構成

```text
CallRecorder/
├── Program.cs                        # タスクトレイ常駐UI + Generic Host起動
├── appsettings.json                  # 対象アプリ、デバウンス秒数、Whisper設定
├── NativeMethods.txt                 # CsWin32用（今後作成）
├── Models/
│   ├── AppConfig.cs                  # RecorderConfig / WhisperConfig
│   └── RecordingJob.cs               # 送信キュー用モデル（未実装）
├── Services/
│   ├── MicSessionMonitorService.cs   # [未実装] マイクセッション監視＆録音トリガー
│   ├── DualAudioRecorder.cs          # [未実装] マイク＋相手音声の同時録音制御
│   ├── ProcessLoopbackCapture.cs     # [未実装] WASAPI Process Loopback実装
│   └── WhisperDispatcherService.cs   # [未実装] 非同期キュー＆Whisper API送信
└── Utils/
    └── ProcessTreeHelper.cs          # [未実装] Electron系アプリの親PID解決