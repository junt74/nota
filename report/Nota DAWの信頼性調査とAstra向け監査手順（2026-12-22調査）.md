# Nota DAWの信頼性調査

調査日  2026年12月22日　｜　対象リリース  0.63.1

# 制作とライブで優先して確かめたいこと

制作では、録音を取り消したときに音色が変わらないか、復旧後もMIDI割り当てが残るかを最初に確認する。ライブでは、クリップ停止後の発音継続とフェーダー操作による突然の音量変化を優先する。  
以下は nota-daw/nota の公開Issueに基づく報告で、実機での再現確認は行っていない。報告時の版や環境は異なる。件数は発生頻度を示さず、個別の内蔵FXの問題からエンジン全体の品質は判断できない。各番号から原報告を開ける。

# 1　サウンドエンジンと内蔵DSP

[\#1385](https://github.com/nota-daw/nota/issues/1385) LinuxのPipeWireとPreSonus AudioBox 1818VSLで再生時にノイズと音切れ。同一構成のBitwigでは発生しないとの報告。バッファ設定は不明。  
[\#1086](https://github.com/nota-daw/nota/issues/1086) コンプレッサーのステレオ連動時、左右が同振幅・逆極性だと圧縮が効かない。検出前の左右平均で信号が相殺される可能性がある。  
[\#1087](https://github.com/nota-daw/nota/issues/1087) 再生中に先読み時間を変えるとアタックが重複または欠落する。  
[\#1081](https://github.com/nota-daw/nota/issues/1081) ディレイの左右を同じ設定にしてもピーク位置がずれる。  
[\#1080](https://github.com/nota-daw/nota/issues/1080) BPM 40でディレイの2分音符が予定より早く鳴る。  
[\#1082](https://github.com/nota-daw/nota/issues/1082) ディレイを再び有効にすると消えたはずの残響が鳴る。  
[\#1090](https://github.com/nota-daw/nota/issues/1090) Nota Ceilingの初期化直後に上限未満の信号レベルが変化する。  
[\#1083](https://github.com/nota-daw/nota/issues/1083) エフェクトラックの隣接する選択範囲の境界に無音区間が生じる。

# 2　MIDIイベントと発音管理

[\#1389](https://github.com/nota-daw/nota/issues/1389) Spireの内部アルペジエーターがクリップ停止後も鳴り続ける。VST3とAUの両方が報告対象。  
[\#1111](https://github.com/nota-daw/nota/issues/1111) トラック間でMIDIをRipchordに送る構成で発音しない。  
[\#1093](https://github.com/nota-daw/nota/issues/1093) プラグイン画面でPC鍵盤の入力257件のうち256件だけが返り、キー解放が欠落。外部USB MIDIでも起きるかは未確認。  
[\#1068](https://github.com/nota-daw/nota/issues/1068) アルペジエーターのバイパス時に生成済みノートが解放されない。  
[\#1067](https://github.com/nota-daw/nota/issues/1067) Hold解除後も離した鍵盤が再発音する。  
[\#1069](https://github.com/nota-daw/nota/issues/1069) Nota Lengthのバイパス切り替えでノート解放が失われる。  
[\#1070](https://github.com/nota-daw/nota/issues/1070) 鍵盤を離した後にもストラムの予約ノートが鳴る。

# 3　コントローラーと外部機器

[\#1037](https://github.com/nota-daw/nota/issues/1037) クラッシュ復旧時にプロジェクトのMIDI Learn設定が戻らない。通常保存と復旧用保存でmidimap.jsonの扱いが異なるとの報告。  
[\#1101](https://github.com/nota-daw/nota/issues/1101) 履歴復元時に、明示的にリセットした割り当てが現在のグローバル設定に置き換わる。  
[\#1279](https://github.com/nota-daw/nota/issues/1279) Linuxで外部MIDIのピッチ操作が音に反映されても表示が追従しない。  
[\#1048](https://github.com/nota-daw/nota/issues/1048) スマホでフェーダーを短く動かして握り直すと0 dBに戻る場合がある。検証時は出力を絞る。

# 4　録音とシーケンサー

[\#1405](https://github.com/nota-daw/nota/issues/1405) macOS版0.63.1でSessionのオーバーダブ中に発音も録音もできない。  
[\#1045](https://github.com/nota-daw/nota/issues/1045) ちょうど1ループ保持したMIDIノートが0.1拍として記録される。  
[\#1043](https://github.com/nota-daw/nota/issues/1043) Note Off直前のノート別エクスプレッション値が記録から欠落する。  
[\#1052](https://github.com/nota-daw/nota/issues/1052) 同じトラックの録音停止を繰り返すと別トラックの録音が終了する。  
[\#1062](https://github.com/nota-daw/nota/issues/1062) SessionからArrangementへのコピーでループ長が変わる。  
[\#1063](https://github.com/nota-daw/nota/issues/1063) ゲイン、ADSR、逆再生の編集でループ長が変わる。  
[\#1394](https://github.com/nota-daw/nota/issues/1394) 16分音符の設定でも8分音符が入力される場合がある。

# 5　保存・復元とUndo

[\#1378](https://github.com/nota-daw/nota/issues/1378) MIDI録音を取り消すとドラムの音量やADSRまで初期化される。  
[\#1037](https://github.com/nota-daw/nota/issues/1037) 復旧後の再保存でMIDI割り当ての欠落が確定しないか確認する。  
[\#1098](https://github.com/nota-daw/nota/issues/1098) 履歴をコピーとして開く処理が失敗した後、正常に再試行できない。  
[\#1097](https://github.com/nota-daw/nota/issues/1097) 履歴の完全コピーを開く際、他の版にある素材の欠損が通知されない。  
[\#1096](https://github.com/nota-daw/nota/issues/1096) クリップの左端を切り詰めるとエンベロープの位置がずれる。

# 6　VST3・AU互換性

[\#1404](https://github.com/nota-daw/nota/issues/1404) Windows 11 x64版0.63.1でスキャン用実行ファイルが見つからず、再スキャンできない。  
[\#1389](https://github.com/nota-daw/nota/issues/1389) Spireの停止処理をVST3とAUで比較する。  
[\#1111](https://github.com/nota-daw/nota/issues/1111) Ripchordへの経路と、処理後のMIDI出力先を確認する。  
[\#695](https://github.com/nota-daw/nota/issues/695) 機能要望。別PCにないFXのスロット、設定、オートメーションを再保存後も保持したい。

# 7　自動テストとCI

[\#1422](https://github.com/nota-daw/nota/issues/1422) macOS実行環境、経過時間に依存する判定、依存取得などで変更内容と無関係にCIが失敗するとの報告。  
[\#1194](https://github.com/nota-daw/nota/issues/1194) プリセット試験が適用済みの全プリセットを保持し、メモリ不足になる。通常の楽曲制作中のメモリリークとは区別する。

# 付録　Codex／Astraへの調査依頼

以下を上記のIssue一覧とともに渡す。  
https\://github.com/nota-daw/nota を対象に、2027年の楽曲制作とライブ利用に向けて品質監査を行ってください。今回は調査のみとし、製品コードの変更、新機能追加、コミット、pushは行わないでください。

# 調査手順

1\. AGENTS.md、ARCHITECTURE.md、BUILD.md、CONTRIBUTING.mdを読み、最新安定版とdevelopの版およびコミットSHAを記録してください。  
2\. 本文7分野の全Issueについて、現在の状態、コメント、関連PR、修正コミットを確認し、安定版とdevelopでの修正状況を分けてください。  
3\. ソースと既存テストを照合し、実行可能な試験を実施してください。実行条件、期待値、実測値、再現手順、未検証の理由を残してください。  
4\. 個別の実装ミスと複数機能に共通する設計上の問題を切り分け、以下も横断的に監査してください。

# 横断的な監査項目

音声処理　動的メモリ確保、ロック、待機、ファイルI/O、データ競合、最悪処理時間、バッファとサンプルレートの切り替え、C++とC\#の境界、GCの影響。  
MIDI　キュー飽和時の動作、Note On／Offの整合性、停止・バイパス・再接続時の解放、MIDI Clockのジッターとドリフト。  
DSPとホスト　サンプル単位の精度、遅延補正、NaN・Inf・非正規化数、パラメーター変更の連続性、VST3／AUの状態復元と異常終了時の影響範囲。  
データ保全　Undo／Redoの原子性、保存中断時の整合性、復旧前後の設定差分、長時間稼働時のメモリ増加。  
想定環境　Windows 11 x64／ASIO、Apple Silicon Mac／Core Audio、USB MIDI、VST3。44.1・48・96 kHz、32・64・128・256・512サンプル。実機が必要な検証は別に列挙してください。

# 成果物と判断基準

docs/quality-audit/ に以下の日本語レポートを作成してください。  
00-executive-summary.md、01-architecture-review.md、02-audio-engine-dsp.md、03-midi-reliability.md、04-recording-sequencer.md、05-project-integrity.md、06-plugin-hosting.md、07-testing-infrastructure.md、08-remediation-roadmap.md  
各項目に根拠ファイルと行番号、Issue、再現条件、原因候補、影響範囲、重大度、修正難易度、自動化の可否、必要な実機、改善案を記載し、確認済みの事実と推測を区別してください。  
制作とライブの可否を別々に判定し、AIによる継続改善、個人Forkの維持、本家の変更を取り込むコストを評価してください。年間6曲の完成・公開を優先する前提で、12か月の改善順序を提案してください。