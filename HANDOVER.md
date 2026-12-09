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
```

## 4. 確定済みの技術方針・制約事項

1. **通話検知（`MicSessionMonitorService`）**
   - プロセス常駐監視ではなく、既定の録音デバイス（マイク）のオーディオセッションを1〜2秒間隔でポーリング監視する。
   - ホワイトリスト（`Zoom`, `ms-teams`, `Discord`, `slack` 等）のプロセスが `AudioSessionStateActive` になったら録音開始。
   - `Inactive` 後、即停止せず設定秒数（デフォルト8秒）のデバウンス猶予を設けてから録音終了とする。

2. **作業用BGM（Chrome等）との切り離し＆相手音声の録音（`ProcessLoopbackCapture`）**
   - `ActivateAudioInterfaceAsync` + `VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK` を使用。
   - モードは **`PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE`**（ホワイトリスト方式）を採用し、通話アプリ以外の音（ChromeのBGMや通知音）を完全に除外する。
   - ※Google Meet（Chrome上での通話）は対象外で問題なし。

3. **Electron系アプリのマルチプロセス対策（`ProcessTreeHelper`）**
   - Discord / Slack / Teams等はマイク使用PIDと音声出力PIDが異なるため、検知したPIDから親プロセスを遡り「同じ実行ファイル名を持つ最上位の親PID」を特定してProcess Loopbackに渡す。

4. **録音フォーマット・トラック分離（`DualAudioRecorder`）**
   - マイク音声とアプリ音声をミックスせず、別ファイル（`*_mic.wav` / `*_app.wav`）として同時保存する（話者分離精度と発話被り対策のため）。
   - WASAPI出力（48kHz / 32bit Float）をリアルタイムで **16kHz / 16bit / Mono** にリサンプリングして保存する。

5. **Whisper配信（`WhisperDispatcherService`）**
   - 通話終了後の一括送信方式。
   - `System.Threading.Channels` ＋ 起動時ローカルフォルダスキャンで未送信ファイルの取りこぼしを防ぐ。
   - 送信前にRMS等で無音チェックを行い、完全無音ファイルはスキップする。
   - ネットワークエラー時は指数バックオフでリトライ。送信成功後に設定に応じてファイル削除。

## 5. 現在の進捗状況
- プロジェクト作成コマンドと、以下の雛形コードが設計済み：
  - `CallRecorder.csproj`
  - `appsettings.json`
  - `Models/AppConfig.cs`
  - `Program.cs`（二重起動防止Mutex、Generic Host、タスクトレイ常駐コンテキスト）

## 6. 次の実装ステップ（優先順）
1. `Utils/ProcessTreeHelper.cs` と `Services/MicSessionMonitorService.cs` の実装（マイク検知と親PID解決の動作確認）
2. `NativeMethods.txt` の定義と `Services/ProcessLoopbackCapture.cs` の実装（特定アプリ音声のみの録音確認）
3. `Services/DualAudioRecorder.cs` の実装（マイク＋アプリ音声の16kHz/16bit/Mono同時書き出し）
4. `Services/WhisperDispatcherService.cs` の実装と `Program.cs` へのDI登録・結合テスト