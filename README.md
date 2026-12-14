# KanoAyu Partition Magic for Mac (v1.0.0)

macOS 向けの安全設計・初心者向け HDD / SSD パーティション管理＆障害復元アプリケーションです。  
Windows 版 (`v1.0`) 展開用の仕様書・移植ガイド・共通 JSON スキーマも `Win/` ディレクトリに収録しています。

## 主な機能
- **保留キュー & 「適用」時一括書き込み**: 操作ミスのない安全設計。実行前のレイアウトをビジュアル表示し、「適用」ボタンを押した時だけ実ディスクを更新します。
- **アプリ内完結 NTFS / EXT3 エンジン**: macOS 標準の `APFS` / `HFS+` / `ExFAT` / `FAT32` に加え、外部依存なしの純 Swift エンジンで `NTFS` / `EXT3` のフォーマット・ラベル変更・ファイル閲覧＆救出が可能です。
- **紛失パーティション復元ウィザード**: MBR / GPT 情報が消えた Windows / Linux / Mac ドライブから、バックアップ GPT や各種ファイルシステム署名（NTFS バックアップブートセクタ含む）を検出し、中身プレビュー付きで復元できます。
- **仮想ディスクテストラボ**: 実ドライブを使わずに `.img` 仮想ディスクを作成し、操作や障害復元のテストが可能です。

## ビルド方法
```bash
xcodegen generate
xcodebuild test -project KanoAyuPartitionMagic.xcodeproj -scheme KanoAyuPartitionMagic -destination 'platform=macOS'
./Scripts/build_release.sh
```

## ライセンス
MIT License — 詳細は [LICENSE](LICENSE) をご覧ください。
