using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Numerics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Onta.Core;

/// <summary>
/// 送受信で扱うフレーム種別です。
/// </summary>
public enum TransmissionFrameKind
{
    Fh,
    Bh,
    Bd
}

/// <summary>
/// 受信した PCM チャンクを処理するコールバックです。
/// </summary>
/// <param name="left">左チャネルの PCM サンプル列（複素数）。</param>
/// <param name="right">右チャネルの PCM サンプル列（複素数。モノラル時は空）。</param>
public delegate void PcmChunkHandler(ReadOnlySpan<Complex> left, ReadOnlySpan<Complex> right);

/// <summary>
/// ファイル伝送に使用する OFDM/変調パラメータです。
/// </summary>
/// <param name="ActiveSubcarriers">データ部のアクティブサブキャリア数（8〜48 など）。</param>
/// <param name="ModulationScheme">データ部の変調方式（BPSK〜64QAM 等）。</param>
/// <param name="SampleRate">サンプリング周波数（Hz）。既定は <see cref="OfdmConfig.ModemSampleRate"/>。</param>
/// <param name="SamplePeak">PCM 正規化時のピーク振幅目標（0〜1）。</param>
/// <param name="HeaderFftSize">ヘッダー部 OFDM の FFT サイズ。</param>
/// <param name="DataFftSize">データ部 OFDM の FFT サイズ。</param>
/// <param name="HeaderCyclicPrefixLength">ヘッダー部のサイクリックプレフィックス長（サンプル）。</param>
/// <param name="DataCyclicPrefixLength">データ部のサイクリックプレフィックス長（サンプル）。</param>
/// <param name="RandomSeed">インターリーブ等で使う疑似乱数の初期シード。</param>
/// <param name="StereoFrequencyShiftBins">ステレオ時に R 側搬送波をずらすビン数。</param>
/// <param name="ChannelMode">モノラル／ステレオのチャネル構成。</param>
/// <param name="BlockInterleaveFactor">ブロック時系列インターリーブ倍率（1 または 2）。</param>
public sealed record FileWavCodecProfile(
    int ActiveSubcarriers,
    ModulationScheme ModulationScheme,
    int SampleRate = OfdmConfig.ModemSampleRate,
    double SamplePeak = 0.8,
    int HeaderFftSize = 256,
    int DataFftSize = 256,
    int HeaderCyclicPrefixLength = 32,
    int DataCyclicPrefixLength = 16,
    int RandomSeed = 20260904,
    int StereoFrequencyShiftBins = 1,
    ChannelMode ChannelMode = ChannelMode.Stereo,
    int BlockInterleaveFactor = 1)
{

    public byte ModulationModeByte => (byte)ModulationScheme;

    public byte ChannelModeByte => (byte)ChannelMode;
    public int LeadingSilenceSamples => SampleRate / 10;
    public int TrailingSilenceSamples => SampleRate / 10;
    public int UnmodulatedPreambleSamples => SampleRate * 2;
    public int FileHeaderUnmodulatedSamples => SampleRate;
    public int BlockHeaderUnmodulatedSamples => (SampleRate * 3) / 10;
}

/// <summary>
/// 段階デコード時の探索・復号チューニング値です。
/// </summary>
/// <param name="TurboIterationsMin">ターボ復号の最小反復回数。</param>
/// <param name="TurboIterationsMax">ターボ復号の最大反復回数。</param>
/// <param name="TurboLowConfidenceLlr">信頼度が低いとみなす平均 |LLR| の下限。</param>
/// <param name="TurboHighConfidenceLlr">信頼度が高いとみなす平均 |LLR| の上限。</param>
/// <param name="PreferLocalWowTracking">局所ワウ追跡を優先するか。</param>
/// <param name="WowLocalPhaseRangeRad">局所ワウ探索の位相範囲（ラジアン）。</param>
/// <param name="WowLocalAmountRange">局所ワウ探索の振幅（量）範囲。</param>
/// <param name="AdaptiveWowOnlyOnFileHeaderBoundaries">適応ワウ補正を FH 境界付近に限定するか。</param>
/// <param name="ShareStereoWowFromLeft">ステレオ時に L 側で推定したワウを R へ共有するか。</param>
/// <param name="WowSkipRewarpAmountDelta">再ワープをスキップするワウ量の差分しきい値。</param>
/// <param name="WowSkipRewarpPhaseDeltaRad">再ワープをスキップする位相差分しきい値（ラジアン）。</param>
/// <param name="DataSyncMaxFullAttempts">データ同期のフル探索最大試行回数。</param>
/// <param name="DataSyncMaxSoftOnlyAttempts">ソフトのみ同期の最大試行回数。</param>
/// <param name="DataSyncMaxFullAttemptsWhenWowLocked">ワウロック済み時のフル探索最大試行回数。</param>
/// <param name="DataSyncMaxSoftOnlyAttemptsWhenWowLocked">ワウロック済み時のソフトのみ最大試行回数。</param>
/// <param name="SoftLlrAbortMeanAbs">ソフト LLR 平均絶対値がこれ未満なら早期打ち切り。</param>
/// <param name="SoftLlrAbortMeanAbsWhenWowLocked">ワウロック済み時のソフト LLR 打ち切りしきい値。</param>
/// <param name="SoftHardFallbackMinMeanAbsLlr">ソフト失敗後にハードへフォールバックする最小平均 |LLR|。</param>
/// <param name="WowRewarpLookaheadSeconds">ワウ再補正時に先読みする秒数。</param>
public sealed record DecodeRuntimeTuning(
    int TurboIterationsMin = 8,
    int TurboIterationsMax = 12,
    double TurboLowConfidenceLlr = 1.5,
    double TurboHighConfidenceLlr = 4.0,
    bool PreferLocalWowTracking = true,
    double WowLocalPhaseRangeRad = 0.3141592653589793,
    double WowLocalAmountRange = 0.002,
    bool AdaptiveWowOnlyOnFileHeaderBoundaries = true,
    bool ShareStereoWowFromLeft = true,
    double WowSkipRewarpAmountDelta = 0.00025,
    double WowSkipRewarpPhaseDeltaRad = 0.02,
    int DataSyncMaxFullAttempts = 12,
    int DataSyncMaxSoftOnlyAttempts = 8,
    int DataSyncMaxFullAttemptsWhenWowLocked = 4,
    int DataSyncMaxSoftOnlyAttemptsWhenWowLocked = 2,
    double SoftLlrAbortMeanAbs = 0.35,
    double SoftLlrAbortMeanAbsWhenWowLocked = 0.55,
    double SoftHardFallbackMinMeanAbsLlr = 1.0,
    double WowRewarpLookaheadSeconds = 8.0)
{
    public static DecodeRuntimeTuning Default { get; } = new();
}

/// <summary>
/// 段階デコードの進捗状態と中間結果を保持します。
/// </summary>
public sealed class ProgressiveDecodeState
{
    public bool HeaderReady { get; internal set; }
    public bool Completed { get; internal set; }
    public byte[]? CompletedFile { get; internal set; }
    public string? LastError { get; internal set; }
    public int AcceptedBlockCount { get; internal set; }
    public int BlockCount { get; internal set; }
    public long FileSize { get; internal set; }

    public CoreExecutionStatusBoard StatusBoard { get; }

    internal int SourceLength;

    internal int Pass;

    internal int Local;

    internal int WarpedCursor;

    internal long LogicalOffset;
    /// <summary>
    /// 現在の PCM バッファ先頭が、元ストリーム全体の何サンプル目に相当するかを示します。
    /// ストリーミング受信で先頭を破棄した場合でも時刻基準を維持します。
    /// </summary>
    internal long StreamSampleBase;

    /// <summary>
    /// 初回 FH 復号開始時の元ストリーム上の位置です（未設定は負値）。以降の実測位置との差から時間軸のずれ率を求めます。
    /// </summary>
    internal long DriftOriginAbsolute = -1;

    /// <summary>初回 FH 復号開始時の論理サンプル位置です。</summary>
    internal long DriftOriginLogical;

    /// <summary>ブロック復号に失敗し、次ブロックの前に BH 位置の再探索が必要なとき true です。</summary>
    internal bool PendingBlockResync;

    /// <summary>
    /// BD 失敗後の再探索で無変調区間が見つからなかったときに、カーソル（BD 先頭）から進める量です（シンボル追従で読み終えた BD 末尾まで）。0 なら 1 シンボル進めます。
    /// </summary>
    /// <remarks>バッファ先頭が捨てられてもずれないよう、位置ではなくカーソルからの相対量で持つ。</remarks>
    internal int ResyncFallbackAdvance;

    /// <summary><see cref="ResyncFallbackAdvance"/> に対応する論理サンプル位置の進み量です。</summary>
    internal long ResyncFallbackLogicalAdvance;

    /// <summary>
    /// 再探索で見つけた BH から現ブロックを読み始めたとき true です（途中 FH の位置でも FH を読まない）。ブロックを読み終えたら false に戻します。
    /// </summary>
    internal bool ResyncedAtBlockHeader;

    /// <summary>
    /// 全パスを読み終えて欠けブロックが残り、テープの再生し直し（次の BH）を待っているとき true です。
    /// この間は BH が見つかるまでブロックを NG にせず読み進めます。
    /// </summary>
    internal bool AwaitingReread;

    internal byte[]?[]? OutputSlots;

    internal bool[]? SlotAccepted;

    internal (double Amount, double WowPhase, double FlutterPhase)? TrackedWow;

    internal bool HasTrackedWow;
    /// <summary>true のとき区間補正モデル、false のとき全体補正モデルを使用します。</summary>
    internal bool UseSegmentWowModel;
    /// <summary>オープニング区間での WOW 探索を実施済みかを示します。</summary>
    internal bool OpeningWowSearchDone;
    /// <summary>最後にオープニング WOW 推定を行った入力長（サンプル）です。</summary>
    internal int LastOpeningWowEstimateAtSamples;

    internal CoreFrameKind CurrentFrame = CoreFrameKind.Fh;

    internal int CurrentBlockIndex = -1;

    internal int HeaderRsDecodeCount;

    internal int DataBlocksDecoded;

    internal int DataBlocksAccepted;

    internal int DataAcceptedViaViterbi;

    internal int DataAcceptedViaTurbo;

    internal int DataFallbackUsed;

    internal int DataTotalAttempts;

    internal string? ReceivedFileName;

    /// <summary>FH/BH から得たファイル全体ハッシュ（SHA-256 の 16 進）。</summary>
    internal string? ReceivedFileHashHex;

    internal Dictionary<string, int> BlockHashOwners { get; } = new(StringComparer.Ordinal);

    internal Dictionary<int, byte[]> BlockDataModulationByIndex { get; } = [];

    internal Dictionary<int, byte[]> BlockExpectedHashByIndex { get; } = [];

    /// <summary>BH で宣言されたブロックペイロードサイズ（バイト）。</summary>
    internal Dictionary<int, int> BlockSizeByIndex { get; } = [];

    /// <summary>BD 受信結果（true=成功 / false=失敗）。キーがある＝BD 処理済み。</summary>
    internal Dictionary<int, bool> BlockBdOutcomeByIndex { get; } = [];

    internal Dictionary<int, string> BlockHeaderIdentityByIndex { get; } = [];

    internal Dictionary<string, byte[]> OrphanPayloadByHash { get; } = new(StringComparer.Ordinal);

    internal Dictionary<string, string> OrphanDetailByHash { get; } = new(StringComparer.Ordinal);

    /// <summary>孤立ブロックキー → BH データ変調 4 バイト。</summary>
    internal Dictionary<string, byte[]> OrphanDataModulationByHash { get; } = new(StringComparer.Ordinal);

    /// <summary>孤立ブロックキー → 最後に受信した日時（UTC）。</summary>
    internal Dictionary<string, DateTime> OrphanReceivedAtUtcByHash { get; } = new(StringComparer.Ordinal);

    internal int? DetectedDataSubcarriers;
    internal ModulationScheme? DetectedModulationScheme;

    /// <summary>
    /// FH 確定時にファイル名・サイズ・ブロック数を通知します。
    /// </summary>
    public Action<string, long, int, DateTime?, DateTime?>? FileHeaderReady;

    /// <summary>
    /// FH 未受信のまま BH を受けたとき、ファイルハッシュ（SHA-256 16 進）から受信履歴上のファイル情報を引きます。未登録なら null を返します。
    /// </summary>
    public Func<string, KnownReceiveFile?>? ResolveKnownFile;

    /// <summary>FH 未受信時に BH のファイルハッシュから引いた既知ファイル情報（未登録なら null）。</summary>
    internal KnownReceiveFile? StandaloneKnownFile;

    /// <summary><see cref="StandaloneKnownFile"/> を引いたファイルハッシュ。</summary>
    internal string? StandaloneKnownFileHash;

    /// <summary>FH 未受信時に復号済みで BD 待ちの BH（未保留は null）。</summary>
    internal byte[]? StandalonePendingHeader;

    /// <summary>保留中 BH の変調部先頭（元ストリーム基準）。</summary>
    internal long StandalonePendingBhStart = -1;

    /// <summary>保留中 BH に続く BD の先頭（元ストリーム基準）。</summary>
    internal long StandalonePendingDataStart;

    /// <summary>
    /// FH 未受信で受理した直前の BD で実測した速度比（BD の受信長 ÷ 公称長。未測定は 0）。リアルタイム受信が取り出して速度補正に使います。
    /// </summary>
    internal double StandaloneMeasuredSpeedStep;

    /// <summary>
    /// この状態が共有ボードへ書いてよい世代です。0 は世代ガードなし（ボードを共有しない復号）。
    /// </summary>
    internal int StatusWriterToken;

    /// <summary>
    /// このスレッドの共有ボードへの書き込みを、この状態の世代に合わせます。
    /// </summary>
    internal void AdoptStatusWriter()
    {
        if (StatusWriterToken != 0)
        {
            StatusBoard.AdoptWriter(StatusWriterToken);
        }
    }

    /// <summary>
    /// 画面への FH 通知を外します。次の受信を始めたあと、前の復号が FH を確定しても画面を更新しないためです。
    /// </summary>
    internal void ReleaseReceiveNotifications()
    {
        FileHeaderReady = null;
        ResolveKnownFile = null;
    }

    internal DateTime? SourceCreatedAtUtc;

    internal DateTime? SourceUpdatedAtUtc;

    /// <summary>
    /// 段階デコード状態を初期化します。
    /// </summary>
    /// <param name="statusBoard">
    /// 画面と共有する状態メモリ。省略時は専用ボードを生成します。
    /// </param>
    public ProgressiveDecodeState(CoreExecutionStatusBoard? statusBoard = null)
    {
        StatusBoard = statusBoard ?? new CoreExecutionStatusBoard();
    }

    /// <summary>
    /// 段階デコード状態を初期化します。
    /// </summary>
    public void Reset()
    {
        HeaderReady = false;
        Completed = false;
        CompletedFile = null;
        LastError = null;
        AcceptedBlockCount = 0;
        BlockCount = 0;
        FileSize = 0;
        SourceLength = 0;
        Pass = 0;
        Local = 0;
        WarpedCursor = 0;
        LogicalOffset = 0;
        StreamSampleBase = 0;
        DriftOriginAbsolute = -1;
        DriftOriginLogical = 0;
        PendingBlockResync = false;
        ResyncFallbackAdvance = 0;
        ResyncFallbackLogicalAdvance = 0;
        ResyncedAtBlockHeader = false;
        AwaitingReread = false;
        OutputSlots = null;
        SlotAccepted = null;
        TrackedWow = null;
        HasTrackedWow = false;
        UseSegmentWowModel = false;
        OpeningWowSearchDone = false;
        LastOpeningWowEstimateAtSamples = 0;
        CurrentFrame = CoreFrameKind.Fh;
        CurrentBlockIndex = -1;
        HeaderRsDecodeCount = 0;
        DataBlocksDecoded = 0;
        DataBlocksAccepted = 0;
        DataAcceptedViaViterbi = 0;
        DataAcceptedViaTurbo = 0;
        DataFallbackUsed = 0;
        DataTotalAttempts = 0;
        ReceivedFileName = null;
        ReceivedFileHashHex = null;
        SourceCreatedAtUtc = null;
        SourceUpdatedAtUtc = null;
        BlockHashOwners.Clear();
        BlockDataModulationByIndex.Clear();
        BlockExpectedHashByIndex.Clear();
        BlockSizeByIndex.Clear();
        BlockBdOutcomeByIndex.Clear();
        BlockHeaderIdentityByIndex.Clear();
        OrphanPayloadByHash.Clear();
        OrphanDetailByHash.Clear();
        OrphanDataModulationByHash.Clear();
        OrphanReceivedAtUtcByHash.Clear();
        DetectedDataSubcarriers = null;
        DetectedModulationScheme = null;
        StandaloneKnownFile = null;
        StandaloneKnownFileHash = null;
        StandalonePendingHeader = null;
        StandalonePendingBhStart = -1;
        StandalonePendingDataStart = 0;
        StandaloneMeasuredSpeedStep = 0;
        StatusBoard.Reset();
    }

    /// <summary>
    /// FH の再同期用に段階デコード状態を初期化します。FH 未受信のまま受けたブロック（不明ブロック・BH メタ・BD 成否）は残します。
    /// </summary>
    internal void ResetForResync()
    {
        var orphanPayloads = OrphanPayloadByHash.ToArray();
        var orphanDetails = OrphanDetailByHash.ToArray();
        var orphanModulations = OrphanDataModulationByHash.ToArray();
        var orphanReceivedAt = OrphanReceivedAtUtcByHash.ToArray();
        var modulations = BlockDataModulationByIndex.ToArray();
        var hashes = BlockExpectedHashByIndex.ToArray();
        var sizes = BlockSizeByIndex.ToArray();
        var outcomes = BlockBdOutcomeByIndex.ToArray();
        var identities = BlockHeaderIdentityByIndex.ToArray();
        var fileHash = ReceivedFileHashHex;
        var knownFile = StandaloneKnownFile;
        var knownFileHash = StandaloneKnownFileHash;

        Reset();

        foreach (var pair in orphanPayloads)
        {
            OrphanPayloadByHash[pair.Key] = pair.Value;
        }

        foreach (var pair in orphanDetails)
        {
            OrphanDetailByHash[pair.Key] = pair.Value;
        }

        foreach (var pair in orphanModulations)
        {
            OrphanDataModulationByHash[pair.Key] = pair.Value;
        }

        foreach (var pair in orphanReceivedAt)
        {
            OrphanReceivedAtUtcByHash[pair.Key] = pair.Value;
        }

        foreach (var pair in modulations)
        {
            BlockDataModulationByIndex[pair.Key] = pair.Value;
        }

        foreach (var pair in hashes)
        {
            BlockExpectedHashByIndex[pair.Key] = pair.Value;
        }

        foreach (var pair in sizes)
        {
            BlockSizeByIndex[pair.Key] = pair.Value;
        }

        foreach (var pair in outcomes)
        {
            BlockBdOutcomeByIndex[pair.Key] = pair.Value;
        }

        foreach (var pair in identities)
        {
            BlockHeaderIdentityByIndex[pair.Key] = pair.Value;
        }

        ReceivedFileHashHex = fileHash;
        StandaloneKnownFile = knownFile;
        StandaloneKnownFileHash = knownFileHash;
        AcceptedBlockCount = OrphanPayloadByHash.Count;
    }

    /// <summary>
    /// 共有状態メモリのスナップショットを読み取ります。
    /// </summary>
    /// <returns>進捗・エラー率などを含む実行状態のスナップショット。</returns>
    public CoreExecutionStatus ReadExecutionStatus() => StatusBoard.Read();

    /// <summary>
    /// <see cref="ReadExecutionStatus"/> の互換エイリアスです。
    /// </summary>
    /// <returns>進捗・エラー率などを含む実行状態のスナップショット。</returns>
    public CoreExecutionStatus QueryExecutionStatus() => ReadExecutionStatus();
}

/// <summary>
/// 段階デコード呼び出しの結果状態です。
/// </summary>
public enum ProgressiveDecodeStatus
{
    NeedMoreSamples,
    Completed,
    Failed
}

/// <summary>
/// デコード処理の集計メトリクスです。
/// </summary>
/// <param name="HeaderRsDecodeCount">ヘッダー部の RS 復号実行回数。</param>
/// <param name="DataBlocksDecoded">データブロックの復号試行回数。</param>
/// <param name="DataBlocksAccepted">受理されたデータブロック数。</param>
/// <param name="DataAcceptedViaViterbi">ビタビ経路で受理されたブロック数。</param>
/// <param name="DataAcceptedViaTurbo">ターボ経路で受理されたブロック数。</param>
/// <param name="DataFallbackUsed">ハード／ソフトフォールバックを使った回数。</param>
/// <param name="DataTotalAttempts">データ同期・復号の総試行回数。</param>
public readonly record struct DecodeStageMetrics(
    int HeaderRsDecodeCount,
    int DataBlocksDecoded,
    int DataBlocksAccepted,
    int DataAcceptedViaViterbi,
    int DataAcceptedViaTurbo,
    int DataFallbackUsed,
    int DataTotalAttempts)
{
    public static DecodeStageMetrics Empty { get; } = new(0, 0, 0, 0, 0, 0, 0);
}

/// <summary>
/// ファイルと WAV の相互変換および段階デコードを提供するコーデックです。
/// </summary>
public sealed partial class FileWavCodec
{
    private const int HeaderPilotBytes = 6;

    private const int HeaderVersionBytes = 2;

    private const int HeaderPrefixBytes = HeaderPilotBytes + HeaderVersionBytes;

    private const int CrcBytes = 4;

    /// <summary>FH/BH に載せるファイル全体ハッシュ（SHA-256）のバイト数。</summary>
    private const int FileHashBytes = 32;

    private const int FileNameBytes = 768;

    private const int FileHeaderHashOffset = HeaderPrefixBytes + FileNameBytes;

    private const int FileHeaderAttributesOffset = FileHeaderHashOffset + FileHashBytes;

    private const int FileAttributesBytes = 20;

    private const int FileHeaderSizeOffset = FileHeaderAttributesOffset + FileAttributesBytes;

    private const int FileHeaderBlockCountOffset = FileHeaderSizeOffset + 4;

    /// <summary>ファイルヘッダー長（ファイルサイズ・ブロック数は各 4 バイト。CRC 込み 840）。</summary>
    internal const int FileHeaderBytes = FileHeaderBlockCountOffset + 4 + CrcBytes;

    private const int BlockHeaderIndexOffset = 12;

    private const int BlockHeaderSizeOffset = BlockHeaderIndexOffset + 4;

    private const int BlockHeaderBlockHashOffset = BlockHeaderSizeOffset + 4;

    private const int BlockHeaderFileHashOffset = BlockHeaderBlockHashOffset + 32;

    private const int BlockHeaderBytes = BlockHeaderFileHashOffset + FileHashBytes + CrcBytes;

    private const int HeaderCrcDataOffset = HeaderPrefixBytes;

    private static readonly byte[] HeaderVersion = [0x00, 0x01];

    private static readonly byte[] FileHeaderPilot = [0xF0, 0xE1, 0xD2, 0xC3, 0xB4, 0xA5];

    private static readonly byte[] BlockHeaderPilot = [0x0F, 0x1E, 0x2D, 0x3C, 0x4B, 0x5A];

    /// <summary>1 ブロックの最大ペイロード（バイト）。ターボ符号は 1024 バイト単位で分けて符号化する。</summary>
    public const int DataBlockBytes = 16384;

    private const int DataBlockWithCrcBytes = DataBlockBytes + CrcBytes;

    /// <summary>
    /// 逐次出力（音声出力・ストリーミング WAV）で変調波形に掛ける送出ゲインです（+12 dB）。
    /// </summary>
    /// <remarks>
    /// 変調波形のピークは 0.1〜0.2 程度しかなく、そのままではテープへの記録レベルが低すぎてヒス・ハム・DC に埋もれる。
    /// SC-48 / 64QAM のデータ部でもピークが 1 を超えにくい倍率にしている。
    /// </remarks>
    public const double TransmitOutputGain = 4.0;

    /// <summary>無変調区間の読み飛ばしに持ち越す時間軸ずれ率の上限（±1%）。</summary>
    private const double MaxDriftRate = 0.01;

    /// <summary>BD 受信中に受信レベルがほぼ 0 の状態がこの秒数続いたら、そのブロックを NG にします。</summary>
    /// <remarks>0.2 秒以下の無音は入力段（<see cref="InputSilenceGapRemover"/>）で詰められるので、それより長くする。</remarks>
    private const double SignalLossSeconds = 0.5;

    /// <summary>直前の BH の RMS に対して、この比を下回る受信レベルを「ほぼ 0」とみなします（−30 dB）。</summary>
    private const double SignalLossRatio = 0.03;

    /// <summary>信号消失の判定に使う 1 窓の長さ（秒）です。</summary>
    private const double SignalLossWindowSeconds = 0.01;

    /// <summary>
    /// BD 区間の届いた部分に、受信レベルがほぼ 0 の状態が <see cref="SignalLossSeconds"/> 以上続いているかを調べます。
    /// </summary>
    /// <param name="leftSamples">L チャネル PCM（ヘッダーも L に載る）。</param>
    /// <param name="dataStart">BD の先頭（直前が BH 変調部）。</param>
    /// <returns>信号が消えている場合 true。直前の BH のレベルが低すぎて判定できない場合は false。</returns>
    /// <remarks>テープの停止・ケーブル抜けなどで BD の公称長が届くまで待つと、次の BH の受信が遅れるため途中で打ち切る。</remarks>
    private bool HasSignalLossInDataBlock(Complex[] leftSamples, int dataStart)
    {
        var window = Math.Max(1, (int)(_profile.SampleRate * SignalLossWindowSeconds));
        var referenceStart = Math.Max(0, dataStart - (_profile.SampleRate / 10));
        if (dataStart - referenceStart < window || dataStart > leftSamples.Length)
        {
            return false;
        }

        var referenceRms = Rms(leftSamples, referenceStart, dataStart - referenceStart);
        if (referenceRms < InputSilenceGapRemover.MinSignalLevel)
        {
            return false;
        }

        var threshold = referenceRms * SignalLossRatio;
        var needed = (int)Math.Ceiling(SignalLossSeconds / SignalLossWindowSeconds);
        var run = 0;
        for (var start = dataStart; start + window <= leftSamples.Length; start += window)
        {
            run = Rms(leftSamples, start, window) < threshold ? run + 1 : 0;
            if (run >= needed)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 指定区間の実部の RMS を求めます。
    /// </summary>
    /// <param name="samples">PCM。</param>
    /// <param name="start">区間の先頭。</param>
    /// <param name="count">区間長。</param>
    /// <returns>RMS。</returns>
    private static double Rms(Complex[] samples, int start, int count)
    {
        var energy = 0.0;
        for (var n = start; n < start + count; n++)
        {
            energy += samples[n].Real * samples[n].Real;
        }

        return Math.Sqrt(energy / Math.Max(1, count));
    }

    /// <summary>
    /// ブロック復号失敗後の BH 再探索の結果です。
    /// </summary>
    private enum BlockHeaderSeekResult
    {
        /// <summary>有効な BH を見つけた。</summary>
        Found,

        /// <summary>探索範囲に有効な BH がなかった。</summary>
        NotFound,

        /// <summary>探索範囲がまだ受信しきれていない。</summary>
        NeedMoreSamples
    }

    private const string DataTraceEnvVar = "ONTA_TRACE_DATA_ERRORS";

    internal const int FileHeaderRepeatIntervalBlocks = 16;

    private static readonly ConvolutionalCode.PunctureRate HeaderPunctureRate = ConvolutionalCode.PunctureRate.Rate1_2;

    private readonly FileWavCodecProfile _profile;

    public DecodeStageMetrics LastDecodeStageMetrics { get; private set; } = DecodeStageMetrics.Empty;

    /// <summary>
    /// 指定したプロファイルでコーデックを初期化します。
    /// </summary>
    /// <param name="profile">符号化プロファイル。</param>
    public FileWavCodec(FileWavCodecProfile profile)
    {
        _profile = profile ?? throw new ArgumentNullException(nameof(profile));
        if (_profile.BlockInterleaveFactor is not (1 or 2))
        {
            throw new ArgumentOutOfRangeException(
                nameof(profile),
                _profile.BlockInterleaveFactor,
                "BlockInterleaveFactor must be 1 or 2.");
        }
    }

    /// <summary>
    /// 入力ファイルを WAV へ符号化し、再度復号して結果バイト列を返します。
    /// </summary>
    /// <param name="inputPath">符号化元の入力ファイルパス。</param>
    /// <param name="wavPath">中間 WAV の出力パス。</param>
    /// <param name="restoredPath">復号結果を書き出すパス。省略時はファイル出力しない。</param>
    /// <returns>ラウンドトリップ後に復元されたファイルバイト列。</returns>
    public byte[] EncodeDecodeRoundTrip(string inputPath, string wavPath, string? restoredPath = null)
    {
        if (!File.Exists(inputPath))
        {
            throw new FileNotFoundException(CoreText.InputFileNotFound, inputPath);
        }

        var originalBytes = File.ReadAllBytes(inputPath);
        var fileInfo = new FileInfo(inputPath);
        using (var wavWriter = WavWriter.CreateStreamingPcm16(
                   wavPath,
                   _profile.SampleRate,
                   _profile.SamplePeak,
                   _profile.ChannelMode))
        {
            _ = EncodeFileToSamples(
                originalBytes,
                fileInfo,
                onPcmChunk: (leftChunk, rightChunk) =>
                {
                    wavWriter.WriteChunk(leftChunk, rightChunk);
                },
                retainAllSamples: false);
        }

        var decodedBytes = DecodeWavToFileBytes(wavPath, correctWow: false);
        if (restoredPath is not null)
        {
            File.WriteAllBytes(restoredPath, decodedBytes);
        }

        return decodedBytes;
    }

    /// <summary>
    /// ファイルバイト列を OFDM の PCM サンプルへ変調します。
    /// </summary>
    /// <param name="fileBytes">送信ファイル本体。</param>
    /// <param name="fileInfo">ファイル名／日時などのメタ情報。</param>
    /// <param name="onFrameTransmitted">フレーム送信時コールバック。</param>
    /// <param name="onPcmChunk">PCM チャンク出力ハンドラ。</param>
    /// <param name="retainAllSamples">全サンプルをリスト保持するか。</param>
    /// <param name="cancellationToken">キャンセル用トークン。</param>
    /// <param name="txStatusBoard">送信進捗ボード。</param>
    /// <returns>L/R の PCM サンプル列。</returns>
    public (Complex[] Left, Complex[] Right) EncodeFileToSamples(
        byte[] fileBytes,
        FileInfo fileInfo,
        Action<TransmissionFrameKind>? onFrameTransmitted = null,
        PcmChunkHandler? onPcmChunk = null,
        bool retainAllSamples = true,
        CancellationToken cancellationToken = default,
        CoreExecutionStatusBoard? txStatusBoard = null)
    {
        if (!retainAllSamples && onPcmChunk is null)
        {
            throw new ArgumentException("onPcmChunk is required when retainAllSamples is false.", nameof(onPcmChunk));
        }

        var fileHash = Hash.ComputeSha256(fileBytes);
        var blocks = SplitDataBlocks(fileBytes);
        var blockHashes = new byte[blocks.Count][];
        for (var i = 0; i < blocks.Count; i++)
        {
            blockHashes[i] = Hash.ComputeSha256(blocks[i].Payload);
        }

        var fileHeader = BuildFileHeader(fileInfo, fileBytes.Length, blocks.Count, fileHash);
        var leftPcm = new List<Complex>(1 << 20);
        var rightPcm = new List<Complex>(1 << 20);
        var pcmEmitted = 0;

                if (txStatusBoard is not null)
                {
                    // エンコード開始時は先頭がプリアンブル／FH（L のみ表示）。
                    txStatusBoard.SetFftStereoMode(false);
                }

        /// <summary>
        /// ステレオ時に L/R の PCM 長が一致していることを確認します。
        /// </summary>
        /// <param name="stage">不一致時の例外メッセージに含める処理段階名。</param>
        void EnsureStereoParity(string stage)
        {
            if (_profile.ChannelMode == ChannelMode.Stereo && leftPcm.Count != rightPcm.Count)
            {
                throw new InvalidOperationException(
                    $"Stereo stream length mismatch after {stage}: L={leftPcm.Count}, R={rightPcm.Count}");
            }
        }

        /// <summary>
        /// 未送信の PCM をチャンク分割して onPcmChunk へ送出し、必要ならバッファを破棄します。
        /// </summary>
        void FlushPcmChunk()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (onPcmChunk is null)
            {
                return;
            }

            var remaining = leftPcm.Count - pcmEmitted;
            if (remaining <= 0)
            {
                return;
            }

            var maxFlush = Math.Max(512, _profile.SampleRate / 20);
            while (remaining > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var count = Math.Min(remaining, maxFlush);
                var leftSpan = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(leftPcm).Slice(pcmEmitted, count);
                ReadOnlySpan<Complex> rightSpan = ReadOnlySpan<Complex>.Empty;
                if (_profile.ChannelMode == ChannelMode.Stereo)
                {
                    rightSpan = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(rightPcm).Slice(pcmEmitted, count);
                }

                onPcmChunk(leftSpan, rightSpan);
                pcmEmitted += count;
                remaining -= count;
            }

            if (!retainAllSamples)
            {
                leftPcm.Clear();
                rightPcm.Clear();
                pcmEmitted = 0;
            }

            cancellationToken.ThrowIfCancellationRequested();
        }

        AppendSilence(leftPcm, rightPcm, _profile.LeadingSilenceSamples, stereo: _profile.ChannelMode == ChannelMode.Stereo);
        EnsureStereoParity("leading silence");
        FlushPcmChunk();
        if (_profile.UnmodulatedPreambleSamples > 0)
        {
            var preambleOfdm = CreateHeaderOfdm();
            AppendHeaderPair(leftPcm, rightPcm, preambleOfdm.GenerateUnmodulated(_profile.UnmodulatedPreambleSamples));
            EnsureStereoParity("global preamble");
            FlushPcmChunk();
        }

        var openingHeaderOfdm = CreateHeaderOfdm();
        AppendFileHeaderPacket(leftPcm, rightPcm, openingHeaderOfdm, fileHeader);
        EnsureStereoParity("file header");
        FlushPcmChunk();
        onFrameTransmitted?.Invoke(TransmissionFrameKind.Fh);

        OfdmGenerator? trailingHeaderOfdm = openingHeaderOfdm;
        for (var pass = 0; pass < _profile.BlockInterleaveFactor; pass++)
        {
            var (passSc, passMod) = ResolveInterleavePassModulation(
                pass,
                _profile.ActiveSubcarriers,
                _profile.ModulationScheme);
            var headerOfdm = CreateHeaderOfdm(OfdmConfig.ResolveCarrierGrid(passSc));
            var dataOfdm = CreateDataOfdm(passSc, passMod);
            var dataPunctureRate = ResolveDataPunctureRate(passMod);
            var order = GetBlockEmissionOrder(blocks.Count, pass);
            for (var local = 0; local < order.Length; local++)
            {
                if (local > 0 && (local % FileHeaderRepeatIntervalBlocks) == 0)
                {
                    AppendFileHeaderPacket(leftPcm, rightPcm, headerOfdm, fileHeader);
                    EnsureStereoParity("file header repeat");
                    FlushPcmChunk();
                    onFrameTransmitted?.Invoke(TransmissionFrameKind.Fh);
                }

                var blockIndex = order[local];
                var blockHeader = BuildBlockHeader(
                    subcarriers: (byte)passSc,
                    modulationMode: (byte)passMod,
                    channelMode: _profile.ChannelModeByte,
                    blockIndex: blockIndex,
                    blockSize: blocks[blockIndex].PayloadLength,
                    blockHash: blockHashes[blockIndex],
                    fileHash: fileHash);
                AppendHeaderPackets(
                    leftPcm,
                    rightPcm,
                    headerOfdm,
                    blockHeader,
                    blockHeader,
                    _profile.BlockHeaderUnmodulatedSamples);
                EnsureStereoParity("block header");
                FlushPcmChunk();
                onFrameTransmitted?.Invoke(TransmissionFrameKind.Bh);
                AppendModulatedDataBlock(
                    leftPcm,
                    rightPcm,
                    dataOfdm,
                    blocks[blockIndex].Payload,
                    dataPunctureRate);
                EnsureStereoParity("block data");
                FlushPcmChunk();
                onFrameTransmitted?.Invoke(TransmissionFrameKind.Bd);
            }
        }

        AppendFileHeaderPacket(leftPcm, rightPcm, openingHeaderOfdm, fileHeader);
        EnsureStereoParity("trailing file header");
        FlushPcmChunk();
        onFrameTransmitted?.Invoke(TransmissionFrameKind.Fh);

        AppendSilence(leftPcm, rightPcm, _profile.TrailingSilenceSamples, stereo: _profile.ChannelMode == ChannelMode.Stereo);
        EnsureStereoParity("trailing silence");
        FlushPcmChunk();

        if (!retainAllSamples)
        {
            return (Array.Empty<Complex>(), Array.Empty<Complex>());
        }

        return (leftPcm.ToArray(), rightPcm.ToArray());
    }

    /// <summary>
    /// WAV を読み込み、ファイルバイト列へ復号します。
    /// </summary>
    /// <param name="wavPath">復号対象の WAV ファイルパス。</param>
    /// <param name="correctWow">ワウ・フラッター補正を行うか。</param>
    /// <param name="wowParams">既知のワウパラメータ。null なら推定する。</param>
    /// <param name="tuning">復号探索・反復のチューニング値。null なら既定値。</param>
    /// <returns>復号して得た元ファイルのバイト列。</returns>
    public byte[] DecodeWavToFileBytes(
        string wavPath,
        bool correctWow = true,
        (double Amount, double WowPhase, double FlutterPhase)? wowParams = null,
        DecodeRuntimeTuning? tuning = null)
    {
        var (leftSamples, rightSamples) = WavReader.ReadPcm16(wavPath);
        return DecodePcmSamplesToFileBytes(leftSamples, rightSamples, correctWow, wowParams, tuning);
    }

    /// <summary>
    /// PCM サンプル列をファイルバイト列へ復号します。
    /// </summary>
    /// <param name="leftSamples">左チャネルの PCM サンプル列。</param>
    /// <param name="rightSamples">右チャネルの PCM サンプル列（モノラル時は空可）。</param>
    /// <param name="correctWow">ワウ・フラッター補正を行うか。</param>
    /// <param name="wowParams">既知のワウパラメータ。null なら推定する。</param>
    /// <param name="tuning">復号探索・反復のチューニング値。null なら既定値。</param>
    /// <returns>復号して得た元ファイルのバイト列。</returns>
    public byte[] DecodePcmSamplesToFileBytes(
        Complex[] leftSamples,
        Complex[] rightSamples,
        bool correctWow = true,
        (double Amount, double WowPhase, double FlutterPhase)? wowParams = null,
        DecodeRuntimeTuning? tuning = null)
    {
        LastDecodeStageMetrics = DecodeStageMetrics.Empty;
        var state = new ProgressiveDecodeState();
        var status = DecodePcmSamplesProgressive(
            leftSamples,
            rightSamples,
            state,
            correctWow,
            wowParams,
            tuning,
            allowIncomplete: false);
        LastDecodeStageMetrics = BuildDecodeStageMetrics(state);
        if (status == ProgressiveDecodeStatus.Completed && state.CompletedFile is not null)
        {
            return state.CompletedFile;
        }

        throw new InvalidDataException(state.LastError ?? "Decode failed.");
    }

    /// <summary>
    /// 段階デコード状態から集計メトリクスを生成します。
    /// </summary>
    /// <param name="state">集計元の段階デコード状態。</param>
    /// <returns>ヘッダー／データ復号回数などを含むメトリクス。</returns>
    private static DecodeStageMetrics BuildDecodeStageMetrics(ProgressiveDecodeState state)
    {
        return new DecodeStageMetrics(
            HeaderRsDecodeCount: state.HeaderRsDecodeCount,
            DataBlocksDecoded: state.DataBlocksDecoded,
            DataBlocksAccepted: state.DataBlocksAccepted,
            DataAcceptedViaViterbi: state.DataAcceptedViaViterbi,
            DataAcceptedViaTurbo: state.DataAcceptedViaTurbo,
            DataFallbackUsed: state.DataFallbackUsed,
            DataTotalAttempts: state.DataTotalAttempts);
    }

    /// <summary>
    /// PCM サンプル列を入力として段階デコードを実行します。
    /// </summary>
    /// <param name="leftSamples">左チャネルの PCM サンプル列。</param>
    /// <param name="rightSamples">右チャネルの PCM サンプル列（モノラル時は空可）。</param>
    /// <param name="state">進捗と中間結果を保持する段階デコード状態。</param>
    /// <param name="correctWow">ワウ・フラッター補正を行うか。</param>
    /// <param name="wowParams">既知のワウパラメータ。null なら推定する。</param>
    /// <param name="tuning">復号探索・反復のチューニング値。null なら既定値。</param>
    /// <param name="allowIncomplete">未完了でも NeedMoreSamples を返すか。false なら失敗扱い。</param>
    /// <returns>完了／追加サンプル待ち／失敗のいずれかの状態。</returns>
    public ProgressiveDecodeStatus DecodePcmSamplesProgressive(
        Complex[] leftSamples,
        Complex[] rightSamples,
        ProgressiveDecodeState state,
        bool correctWow = true,
        (double Amount, double WowPhase, double FlutterPhase)? wowParams = null,
        DecodeRuntimeTuning? tuning = null,
        bool allowIncomplete = true)
    {
        ArgumentNullException.ThrowIfNull(state);
        tuning ??= DecodeRuntimeTuning.Default;
        state.AdoptStatusWriter();
        state.LastError = null;

        if (state.Completed && state.CompletedFile is not null)
        {
            return ProgressiveDecodeStatus.Completed;
        }

        if (_profile.ChannelMode == ChannelMode.Mono && rightSamples.Length != 0)
        {
            state.LastError = CoreText.MonoNeedsOneChannelWav;
            return ProgressiveDecodeStatus.Failed;
        }

        if (_profile.ChannelMode == ChannelMode.Stereo && rightSamples.Length != leftSamples.Length)
        {
            state.LastError = CoreText.StereoNeedsTwoChannelWav;
            return ProgressiveDecodeStatus.Failed;
        }

        if (leftSamples.Length < state.SourceLength)
        {
            if (state.StreamSampleBase <= 0)
            {
                state.Reset();
            }
        }

        state.SourceLength = leftSamples.Length;

        var headerOfdm = CreateHeaderOfdm();
        var dataOfdmCache = new Dictionary<(int Sc, ModulationScheme Mod), OfdmGenerator>();

        /// <summary>
        /// サブキャリア数と変調方式に対応するデータ部 OFDM 生成器をキャッシュから取得または生成します。
        /// </summary>
        /// <param name="activeSubcarriers">アクティブサブキャリア数。</param>
        /// <param name="modulationScheme">データ部の変調方式。</param>
        /// <returns>対応する OfdmGenerator。</returns>
        OfdmGenerator ResolveDataOfdmFor(int activeSubcarriers, ModulationScheme modulationScheme)
        {
            var key = (activeSubcarriers, modulationScheme);
            if (dataOfdmCache.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var created = CreateDataOfdm(activeSubcarriers, modulationScheme);
            dataOfdmCache[key] = created;
            return created;
        }

        var fhPacketSamples = HeaderPacketSamples(headerOfdm, FileHeaderBytes, _profile.FileHeaderUnmodulatedSamples);
        var bhPacketSamplesBase = HeaderPacketSamples(headerOfdm, BlockHeaderBytes, _profile.BlockHeaderUnmodulatedSamples);

        var adaptiveWow = wowParams is null && correctWow && !state.HasTrackedWow;
        if (wowParams is { } known)
        {
            ApplyTrackedWowToBuffers(
                headerOfdm,
                ref leftSamples,
                ref rightSamples,
                known,
                state.StreamSampleBase,
                useSegmentModel: state.StreamSampleBase != 0 || state.UseSegmentWowModel);
            state.TrackedWow = known;
            state.HasTrackedWow = true;
        }
        else if (state.HasTrackedWow && state.TrackedWow is { } tracked)
        {
            ApplyTrackedWowToBuffers(
                headerOfdm,
                ref leftSamples,
                ref rightSamples,
                tracked,
                state.StreamSampleBase,
                useSegmentModel: state.UseSegmentWowModel || state.StreamSampleBase != 0);
        }
        else if (adaptiveWow)
        {
            var minForOpeningWow = _profile.LeadingSilenceSamples
                + _profile.UnmodulatedPreambleSamples
                + Math.Max(headerOfdm.SamplesPerOfdmSymbol * 16, _profile.SampleRate / 4);
            var retryGap = Math.Max(_profile.SampleRate * 2, headerOfdm.SamplesPerOfdmSymbol * 64);
            var canRetryEstimate = state.OpeningWowSearchDone
                && !state.HasTrackedWow
                && leftSamples.Length >= state.LastOpeningWowEstimateAtSamples + retryGap;
            var shouldSearch = leftSamples.Length >= minForOpeningWow
                && (!state.OpeningWowSearchDone || canRetryEstimate);

            if (shouldSearch)
            {
                state.OpeningWowSearchDone = true;
                state.LastOpeningWowEstimateAtSamples = leftSamples.Length;
                state.StatusBoard.SetProgress(new CoreProgressInfo(
                    CurrentFrame: CoreFrameKind.Fh,
                    CurrentBlockIndex: -1,
                    PassIndex: 0,
                    AcceptedBlockCount: 0,
                    TotalBlockCount: 0,
                    ProgressPercent: 2.5));

                (double Amount, double WowPhase, double FlutterPhase)? lockedWow = null;
                var useSegmentCorrectModel = false;
                var preambleStart = _profile.LeadingSilenceSamples;
                var preambleCount = Math.Min(
                    _profile.UnmodulatedPreambleSamples,
                    Math.Max(0, leftSamples.Length - preambleStart));

                var rawPreambleScore = preambleCount >= headerOfdm.SamplesPerOfdmSymbol * 16
                    ? headerOfdm.ScorePreambleMatchForDiagnostics(
                        leftSamples,
                        preambleStart,
                        preambleCount,
                        useRightChannel: false)
                    : 0.0;

                if (rawPreambleScore >= 0.70
                    || CanDecodeOpeningFileHeaderAsIs(leftSamples, rightSamples, headerOfdm))
                {
                    lockedWow = (0.0, 0.0, 0.0);
                    useSegmentCorrectModel = false;
                    state.StatusBoard.SetProgress(new CoreProgressInfo(
                        CurrentFrame: CoreFrameKind.Fh,
                        CurrentBlockIndex: -1,
                        PassIndex: 0,
                        AcceptedBlockCount: 0,
                        TotalBlockCount: 0,
                        ProgressPercent: 3.5));
                }
                else
                {
                    var tryMatch = !canRetryEstimate
                        && preambleCount >= headerOfdm.SamplesPerOfdmSymbol * 16;
                    var openingDiag = tryMatch
                        ? headerOfdm.MatchWowParametersForDiagnostics(
                            leftSamples,
                            useRightChannel: false,
                            preambleStart,
                            preambleCount,
                            onProgress: (done, total) =>
                            {
                                var frac = total <= 0 ? 0.0 : done / (double)total;
                                state.StatusBoard.SetProgress(new CoreProgressInfo(
                                    CurrentFrame: CoreFrameKind.Fh,
                                    CurrentBlockIndex: -1,
                                    PassIndex: 0,
                                    AcceptedBlockCount: 0,
                                    TotalBlockCount: 0,
                                    ProgressPercent: Math.Clamp(2.5 + (0.7 * frac), 2.5, 3.2)));
                            })
                        : null;
                    if (openingDiag is { } d && d.BestScore >= 0.50)
                    {
                        lockedWow = headerOfdm.RefineWowParametersForCorrectModel(
                            leftSamples,
                            useRightChannel: false,
                            preambleStart,
                            preambleCount,
                            d.Amount,
                            d.WowPhase,
                            d.FlutterPhase,
                            onProgress: (done, total) =>
                            {
                                var frac = total <= 0 ? 0.0 : done / (double)total;
                                state.StatusBoard.SetProgress(new CoreProgressInfo(
                                    CurrentFrame: CoreFrameKind.Fh,
                                    CurrentBlockIndex: -1,
                                    PassIndex: 0,
                                    AcceptedBlockCount: 0,
                                    TotalBlockCount: 0,
                                    ProgressPercent: Math.Clamp(3.2 + (0.7 * frac), 3.2, 3.9)));
                            });
                        useSegmentCorrectModel = false;
                    }
                    else
                    {
                        if (leftSamples.Length <= _profile.SampleRate * 12)
                        {
                            lockedWow = TryEstimateWowByOpeningFileHeader(
                                leftSamples,
                                rightSamples,
                                headerOfdm,
                                onProgress: (done, total) =>
                                {
                                    var frac = total <= 0 ? 0.0 : done / (double)total;
                                    state.StatusBoard.SetProgress(new CoreProgressInfo(
                                        CurrentFrame: CoreFrameKind.Fh,
                                        CurrentBlockIndex: -1,
                                        PassIndex: 0,
                                        AcceptedBlockCount: 0,
                                        TotalBlockCount: 0,
                                        ProgressPercent: Math.Clamp(2.5 + (1.4 * frac), 2.5, 3.9)));
                                });
                            useSegmentCorrectModel = lockedWow is not null;
                        }
                        else
                        {
                            lockedWow = null;
                            useSegmentCorrectModel = false;
                        }
                    }
                }

                if (lockedWow is { } wow)
                {
                    if (Math.Abs(wow.Amount) > 1e-12)
                    {
                        state.StatusBoard.SetProgress(new CoreProgressInfo(
                            CurrentFrame: CoreFrameKind.Fh,
                            CurrentBlockIndex: -1,
                            PassIndex: 0,
                            AcceptedBlockCount: 0,
                            TotalBlockCount: 0,
                            ProgressPercent: 4.0));
                        ApplyTrackedWowToBuffers(
                            headerOfdm,
                            ref leftSamples,
                            ref rightSamples,
                            wow,
                            state.StreamSampleBase,
                            useSegmentModel: useSegmentCorrectModel || state.StreamSampleBase != 0);
                        state.UseSegmentWowModel = useSegmentCorrectModel || state.StreamSampleBase != 0;
                    }

                    state.TrackedWow = wow;
                    state.HasTrackedWow = true;
                    adaptiveWow = false;
                }
            }
        }

        var trackedWow = state.TrackedWow ?? (Amount: 0.01, WowPhase: 0.0, FlutterPhase: 0.0);
        var hasTrackedWow = state.HasTrackedWow;

        var warpedCursor = state.HeaderReady ? state.WarpedCursor : 0;
        var logicalOffset = state.HeaderReady ? state.LogicalOffset : 0L;
        var coarseRadius = Math.Max(headerOfdm.SamplesPerOfdmSymbol * 8, _profile.SampleRate / 50);
        var fineRadius = Math.Max(headerOfdm.SamplesPerOfdmSymbol * 2, _profile.SampleRate / 200);
        var rewarpLookaheadSamples = Math.Max(
            headerOfdm.SamplesPerOfdmSymbol * 64,
            (int)(Math.Max(1.0, tuning.WowRewarpLookaheadSeconds) * _profile.SampleRate));

        /// <summary>
        /// 残サンプル数をワウ再ワープの先読み上限で打ち切ります。
        /// </summary>
        /// <param name="remaining">カーソル以降に残っているサンプル数。</param>
        /// <returns>実際に再ワープするサンプル数。</returns>
        int ResolveRewarpLength(int remaining) =>
            Math.Min(remaining, rewarpLookaheadSamples);

        /// <summary>
        /// 現在のワープカーソル・論理オフセット・追跡ワウを state へ書き戻します。
        /// </summary>
        void PersistCursor()
        {
            state.WarpedCursor = warpedCursor;
            state.LogicalOffset = logicalOffset;
            state.TrackedWow = hasTrackedWow ? trackedWow : state.TrackedWow;
            state.HasTrackedWow = hasTrackedWow;
        }

        /// <summary>
        /// 進捗・誤り率・ワウ・ファイル情報を共有ステータスボードへ反映します。
        /// </summary>
        /// <param name="frame">現在処理中のフレーム種別。</param>
        /// <param name="blockIndex">現在のブロック番号（不明時は負値）。</param>
        /// <param name="errorRatePercent">表示する誤り率（%）。null なら更新しない。</param>
        /// <param name="blockFraction">現ブロック内の局所進捗（0〜1）。</param>
        /// <param name="decoderKind">誤り率に紐づける復号器種別。</param>
        void PublishStatus(
            CoreFrameKind frame,
            int blockIndex,
            double? errorRatePercent = null,
            double blockFraction = 0.0,
            CoreEccDecoderKind decoderKind = CoreEccDecoderKind.Viterbi)
        {
            state.CurrentFrame = frame;
            state.CurrentBlockIndex = blockIndex;
            var blockCount = Math.Max(0, state.BlockCount);
            var totalWork = Math.Max(1, Math.Max(1, blockCount) * Math.Max(1, _profile.BlockInterleaveFactor));
            var doneWork = state.HeaderReady
                ? (state.Pass * Math.Max(1, blockCount)) + state.Local + Math.Clamp(blockFraction, 0.0, 0.999)
                : 0;
            var percent = state.Completed
                ? 100.0
                : !state.HeaderReady
                    ? 2.0
                    : Math.Clamp(5.0 + (90.0 * doneWork / totalWork), 0.0, 99.0);

            // 受信詳細のブロックメーター用。全体進捗とは独立した局所進捗。
            var blockLocal = 0.0;
            if (blockIndex >= 0)
            {
                blockLocal = frame switch
                {
                    CoreFrameKind.Bh => 20.0,
                    CoreFrameKind.Bd => Math.Clamp(20.0 + (79.0 * Math.Clamp(blockFraction, 0.0, 1.0)), 20.0, 99.0),
                    _ => 0.0
                };
            }

            state.StatusBoard.SetProgress(new CoreProgressInfo(
                CurrentFrame: frame,
                CurrentBlockIndex: blockIndex,
                PassIndex: state.Pass,
                AcceptedBlockCount: state.AcceptedBlockCount,
                TotalBlockCount: blockCount,
                ProgressPercent: percent,
                CurrentBlockProgressPercent: blockLocal));

            state.StatusBoard.SetErrorFrameKind(frame);

            if (errorRatePercent is { } err)
            {
                state.StatusBoard.SetErrorRate(err, frame, decoderKind);
            }

            if (hasTrackedWow)
            {
                // ヘッダー中も L ロック済みモデルで表示する（途中 FH での再推定はしない）。
                var sampleIndex = state.StreamSampleBase + Math.Max(0L, logicalOffset);
                state.StatusBoard.SetWowFlutterTracking(
                    trackedWow.Amount,
                    trackedWow.WowPhase,
                    trackedWow.FlutterPhase,
                    _profile.SampleRate,
                    sampleIndex);
            }

            if (state.HeaderReady)
            {
                state.StatusBoard.SetFileInfo(
                    string.IsNullOrWhiteSpace(state.ReceivedFileName) ? state.StatusBoard.FileName : state.ReceivedFileName,
                    $"{state.FileSize:N0} bytes",
                    blockCount.ToString());
            }
        }

        /// <summary>
        /// カーソルを保存し、継続受信なら NeedMoreSamples、そうでなければ Failed を返します。
        /// </summary>
        /// <param name="detail">失敗時に state.LastError へ設定する詳細（省略可）。</param>
        /// <returns>サンプル不足または失敗の段階デコード結果。</returns>
        ProgressiveDecodeStatus NeedMoreOrFail(string? detail = null)
        {
            PersistCursor();
            if (allowIncomplete)
            {
                state.LastError = null;
                return ProgressiveDecodeStatus.NeedMoreSamples;
            }

            state.LastError = detail ?? "Incomplete PCM stream for decode.";
            return ProgressiveDecodeStatus.Failed;
        }

        /// <summary>
        /// 初回 FH 以降に実測した、公称時間軸に対する受信時間軸のずれ率を返します（正なら受信側が長い）。
        /// </summary>
        /// <returns>ずれ率。測定区間が短い場合は 0。</returns>
        /// <remarks>速度推定はプリアンブル終端の瞬時速度なのでワウ分だけ平均速度からずれる。その残差を FH 以降の長い区間で測る。</remarks>
        double MeasuredDriftRate()
        {
            if (state.DriftOriginAbsolute < 0)
            {
                return 0.0;
            }

            var elapsedLogical = logicalOffset - state.DriftOriginLogical;
            if (elapsedLogical < _profile.SampleRate)
            {
                return 0.0;
            }

            var elapsedActual = state.StreamSampleBase + warpedCursor - state.DriftOriginAbsolute;
            return Math.Clamp((elapsedActual - elapsedLogical) / (double)elapsedLogical, -MaxDriftRate, MaxDriftRate);
        }

        /// <summary>
        /// 無変調区間の公称長を、実測したずれ率で受信時間軸の長さへ換算します。
        /// </summary>
        /// <param name="nominalSamples">無変調区間の公称サンプル数。</param>
        /// <returns>読み飛ばすサンプル数。</returns>
        /// <remarks>無変調区間ではシンボル追従が効かないため、ずれをここで持ち越さないと次ヘッダーの同期窓を外れる。</remarks>
        int DriftAdjustedSkip(int nominalSamples) =>
            nominalSamples + (int)Math.Round(nominalSamples * MeasuredDriftRate());

        /// <summary>
        /// ヘッダー手前の無変調区間を、ずれ率で換算した長さだけ読み飛ばします（論理位置は公称長だけ進めます）。
        /// </summary>
        /// <param name="nominalSamples">無変調区間の公称サンプル数。</param>
        void SkipDriftAdjustedPreamble(int nominalSamples)
        {
            var skip = DriftAdjustedSkip(nominalSamples);
            SkipHeaderUnmodulatedPreamble(
                leftSamples,
                ref warpedCursor,
                ref logicalOffset,
                skip,
                state.StatusBoard,
                _profile.SampleRate);
            logicalOffset += nominalSamples - skip;
        }

        var lastWowRewarpApplied = false;

        /// <summary>
        /// 適応ワウ推定を行い、必要ならチャネル末尾をその場で再ワープします。
        /// </summary>
        /// <param name="channelSamples">補正対象のチャネル PCM（必要時に置き換え）。</param>
        /// <param name="useRightChannel">R チャネルとして解析する場合 true。</param>
        void ApplyAdaptiveWowCorrection(ref Complex[] channelSamples, bool useRightChannel)
        {
            lastWowRewarpApplied = false;
            if (!adaptiveWow)
            {
                return;
            }

            var remaining = channelSamples.Length - warpedCursor;
            var minWindow = Math.Max(headerOfdm.SamplesPerOfdmSymbol * 16, _profile.SampleRate / 4);
            if (remaining < minWindow)
            {
                return;
            }

            var analysisStart = Math.Max(0, warpedCursor - (_profile.SampleRate / 8));
            var analysisCount = Math.Min(remaining, Math.Max(minWindow, _profile.SampleRate / 2));
            var diag = hasTrackedWow && tuning.PreferLocalWowTracking
                ? headerOfdm.RefineWowParametersNearHintForDiagnostics(
                    channelSamples,
                    useRightChannel,
                    analysisStart,
                    analysisCount,
                    trackedWow.Amount,
                    trackedWow.WowPhase,
                    trackedWow.FlutterPhase,
                    phaseRangeRad: tuning.WowLocalPhaseRangeRad,
                    amountRange: tuning.WowLocalAmountRange)
                : headerOfdm.MatchWowParametersForDiagnostics(
                    channelSamples,
                    useRightChannel,
                    analysisStart,
                    analysisCount);
            if (diag is null)
            {
                return;
            }

            var gain = diag.Value.BestScore - diag.Value.Baseline;
            if (gain < 1e-5)
            {
                return;
            }

            var newParams = (diag.Value.Amount, diag.Value.WowPhase, diag.Value.FlutterPhase);
            var skipRewarp = hasTrackedWow
                && Math.Abs(newParams.Amount - trackedWow.Amount) < tuning.WowSkipRewarpAmountDelta
                && Math.Abs(WrapPhaseDelta(newParams.WowPhase - trackedWow.WowPhase)) < tuning.WowSkipRewarpPhaseDeltaRad
                && Math.Abs(WrapPhaseDelta(newParams.FlutterPhase - trackedWow.FlutterPhase)) < tuning.WowSkipRewarpPhaseDeltaRad;
            trackedWow = newParams;
            hasTrackedWow = true;
            if (skipRewarp)
            {
                return;
            }

            var tailLength = ResolveRewarpLength(channelSamples.Length - warpedCursor);
            if (tailLength <= 0)
            {
                return;
            }

            RewarpTailInPlace(ref channelSamples, warpedCursor, tailLength, newParams.Amount, newParams.WowPhase, newParams.FlutterPhase);
            lastWowRewarpApplied = true;
        }

        /// <summary>
        /// 指定区間にワウ・フラッター逆補正をその場適用します。
        /// </summary>
        /// <param name="channelSamples">補正対象チャネル。</param>
        /// <param name="start">補正開始サンプル位置。</param>
        /// <param name="length">補正するサンプル数。</param>
        /// <param name="amount">ワウ量。</param>
        /// <param name="wowPhase">wow 位相（ラジアン）。</param>
        /// <param name="flutterPhase">flutter 位相（ラジアン）。</param>
        void RewarpTailInPlace(
            ref Complex[] channelSamples,
            int start,
            int length,
            double amount,
            double wowPhase,
            double flutterPhase)
        {
            headerOfdm.CorrectWowFlutterSegmentInPlace(
                channelSamples,
                start,
                length,
                amount,
                wowPhase,
                flutterPhase);
        }

        /// <summary>
        /// L に適応ワウ補正を行い、設定に応じて R へ同じワープを共有適用します。
        /// </summary>
        void ApplyAdaptiveWowCorrectionPair()
        {
            ApplyAdaptiveWowCorrection(ref leftSamples, useRightChannel: false);
            if (_profile.ChannelMode != ChannelMode.Stereo)
            {
                return;
            }

            if (tuning.ShareStereoWowFromLeft)
            {
                if (!hasTrackedWow || !lastWowRewarpApplied)
                {
                    return;
                }

                var remaining = rightSamples.Length - warpedCursor;
                if (remaining <= 0)
                {
                    return;
                }

                RewarpTailInPlace(
                    ref rightSamples,
                    warpedCursor,
                    ResolveRewarpLength(remaining),
                    trackedWow.Amount,
                    trackedWow.WowPhase,
                    trackedWow.FlutterPhase);
                return;
            }

            ApplyAdaptiveWowCorrection(ref rightSamples, useRightChannel: true);
        }

        /// <summary>
        /// 位相差分を −π〜π の範囲へ折り返します。
        /// </summary>
        /// <param name="phase">折り返す前の位相差分（ラジアン）。</param>
        /// <returns>−π〜π に正規化した位相差分。</returns>
        static double WrapPhaseDelta(double phase)
        {
            var twoPi = 2.0 * Math.PI;
            phase %= twoPi;
            if (phase > Math.PI)
            {
                phase -= twoPi;
            }
            else if (phase < -Math.PI)
            {
                phase += twoPi;
            }

            return phase;
        }

        try
        {
            if (!state.HeaderReady)
            {
                PublishStatus(CoreFrameKind.Fh, blockIndex: -1);
                // ヘッダーはモノラル（L のみ）。ステレオ表示にしない。
                state.StatusBoard.SetFftStereoMode(false);

                var minForFh = _profile.LeadingSilenceSamples
                    + _profile.UnmodulatedPreambleSamples
                    + fhPacketSamples
                    + headerOfdm.SamplesPerOfdmSymbol;
                if (leftSamples.Length < minForFh)
                {
                    // FH が届ききっていないだけの間は BH 総当たり（1 回で数十秒かかる）をせず、入力終端の最終試行でだけ探す
                    if (!allowIncomplete && TryDecodeStandaloneBhBdWithoutFileHeader())
                    {
                        return ProgressiveDecodeStatus.Failed;
                    }

                    return NeedMoreOrFail();
                }

                // FH 確定前は in-place wow 補正しない（失敗時に BH+BD only WAV の先頭を壊さない）。
                warpedCursor = SkipSamples(leftSamples, 0, _profile.LeadingSilenceSamples);
                logicalOffset = warpedCursor;
                SkipHeaderUnmodulatedPreamble(
                    leftSamples,
                    ref warpedCursor,
                    ref logicalOffset,
                    _profile.UnmodulatedPreambleSamples,
                    state.StatusBoard,
                    _profile.SampleRate);

                state.StatusBoard.SetProgress(new CoreProgressInfo(
                    CurrentFrame: CoreFrameKind.Fh,
                    CurrentBlockIndex: -1,
                    PassIndex: 0,
                    AcceptedBlockCount: 0,
                    TotalBlockCount: 0,
                    ProgressPercent: 3.0));
                SkipHeaderUnmodulatedPreamble(
                    leftSamples,
                    ref warpedCursor,
                    ref logicalOffset,
                    _profile.FileHeaderUnmodulatedSamples,
                    state.StatusBoard,
                    _profile.SampleRate);
                state.StatusBoard.SetProgress(new CoreProgressInfo(
                    CurrentFrame: CoreFrameKind.Fh,
                    CurrentBlockIndex: -1,
                    PassIndex: 0,
                    AcceptedBlockCount: 0,
                    TotalBlockCount: 0,
                    ProgressPercent: 4.0));

                state.DriftOriginAbsolute = state.StreamSampleBase + warpedCursor;
                state.DriftOriginLogical = logicalOffset;
                byte[] fileHeader;
                try
                {
                    fileHeader = DecodeHeaderPacketSyncedTryingGrids(
                        ref headerOfdm,
                        leftSamples,
                        rightSamples,
                        ref warpedCursor,
                        ref logicalOffset,
                        FileHeaderBytes,
                        FileHeaderPilot,
                        coarseRadius,
                        onSyncProgress: (done, total) =>
                        {
                            var frac = total <= 0 ? 0.0 : done / (double)total;
                            state.StatusBoard.SetProgress(new CoreProgressInfo(
                                CurrentFrame: CoreFrameKind.Fh,
                                CurrentBlockIndex: -1,
                                PassIndex: 0,
                                AcceptedBlockCount: 0,
                                TotalBlockCount: 0,
                                ProgressPercent: Math.Clamp(3.0 + (2.0 * frac), 3.0, 4.9)));
                        },
                        statusBoard: state.StatusBoard,
                        frameKind: CoreFrameKind.Fh);
                    state.HeaderRsDecodeCount++;
                    EnsureHeaderCrc(fileHeader, "file header");
                }
                catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException)
                {
                    // FH 無し（BH+BD only）を想定し、先頭から再スキャンする。
                    // 総当たりは重いので、入力が続く間（allowIncomplete）は行わず最終試行でだけ行う
                    warpedCursor = 0;
                    logicalOffset = 0;
                    hasTrackedWow = false;
                    if (!allowIncomplete && TryDecodeStandaloneBhBdWithoutFileHeader())
                    {
                        state.LastError ??= CoreText.FhMissingSavedAsUnknownBlocks;
                        PersistCursor();
                        return ProgressiveDecodeStatus.Failed;
                    }

                    if (allowIncomplete)
                    {
                        state.LastError = null;
                        PersistCursor();
                        return ProgressiveDecodeStatus.NeedMoreSamples;
                    }

                    state.LastError = ex.Message;
                    PersistCursor();
                    return ProgressiveDecodeStatus.Failed;
                }

                var fileSize = (long)BinaryPrimitives.ReadUInt32BigEndian(fileHeader.AsSpan(FileHeaderSizeOffset, 4));
                var blockCountValue = BinaryPrimitives.ReadUInt32BigEndian(fileHeader.AsSpan(FileHeaderBlockCountOffset, 4));
                if (blockCountValue > int.MaxValue)
                {
                    state.LastError = "Invalid file header size/block count.";
                    state.StatusBoard.Complete(faulted: true, state.LastError);
                    return ProgressiveDecodeStatus.Failed;
                }

                var fhFileName = ReadFileHeaderFileName(fileHeader);
                var sourceCreatedAtUtc = ReadFileHeaderTimestampUtc(fileHeader, FileHeaderAttributesOffset);
                var sourceUpdatedAtUtc = ReadFileHeaderTimestampUtc(fileHeader, FileHeaderAttributesOffset + 7);
                var standaloneFileHash = state.ReceivedFileHashHex;
                var blockCount = (int)blockCountValue;
                state.FileSize = fileSize;
                state.BlockCount = blockCount;
                state.ReceivedFileName = fhFileName;
                state.ReceivedFileHashHex = Convert.ToHexString(fileHeader.AsSpan(FileHeaderHashOffset, FileHashBytes));
                state.SourceCreatedAtUtc = sourceCreatedAtUtc;
                state.SourceUpdatedAtUtc = sourceUpdatedAtUtc;
                state.OutputSlots = new byte[blockCount][];
                state.SlotAccepted = new bool[blockCount];
                state.StandalonePendingHeader = null;
                AdoptStandaloneBlocks(state, standaloneFileHash);
                state.HeaderReady = true;
                state.Pass = 0;
                state.Local = 0;
                PersistCursor();
                // 初回 FH 確定後に L でワウを一度ロック（以降の途中 FH では再推定しない）。
                ApplyAdaptiveWowCorrectionPair();
                var displayName = string.IsNullOrWhiteSpace(fhFileName) ? CoreText.Unknown : fhFileName;
                state.StatusBoard.SetAnalyzing(false);
                state.StatusBoard.SetFileInfo(displayName, $"{fileSize:N0} bytes", blockCount.ToString());
                state.StatusBoard.SetProgress(new CoreProgressInfo(
                    CurrentFrame: CoreFrameKind.Fh,
                    CurrentBlockIndex: -1,
                    PassIndex: 0,
                    AcceptedBlockCount: 0,
                    TotalBlockCount: blockCount,
                    ProgressPercent: 5.0));
                try
                {
                    state.FileHeaderReady?.Invoke(displayName, fileSize, blockCount, sourceCreatedAtUtc, sourceUpdatedAtUtc);
                }
                catch
                {
                }

                PublishStatus(CoreFrameKind.Fh, blockIndex: -1);
            }

            var outputSlots = state.OutputSlots ?? throw new InvalidOperationException("Output slots missing.");
            var slotAccepted = state.SlotAccepted ?? throw new InvalidOperationException("Slot flags missing.");
            var fileSizeReady = state.FileSize;
            var blockCountReady = state.BlockCount;
            var traceDataErrors = string.Equals(
                Environment.GetEnvironmentVariable(DataTraceEnvVar),
                "1",
                StringComparison.Ordinal);

            /// <summary>
            /// ハッシュバイト列を履歴照合用の 16 進キー文字列へ変換します。
            /// </summary>
            /// <param name="hash">変換元のハッシュ値。</param>
            /// <returns>大文字 16 進文字列のキー。</returns>
            static string HashToKey(ReadOnlySpan<byte> hash)
            {
                return Convert.ToHexString(hash);
            }

            /// <summary>
            /// ブロック番号と BH/FH ハッシュからブロックヘッダー同一性キーを組み立てます。
            /// </summary>
            /// <param name="blockIndex">ブロック番号。</param>
            /// <param name="blockHash">ブロックハッシュ（SHA-256）。</param>
            /// <param name="fileHash">ファイル全体ハッシュ（SHA-256）。</param>
            /// <returns>blockIndex:fileHash:blockHash 形式の同一性キー。</returns>
            static string BuildBlockHeaderIdentityKey(long blockIndex, ReadOnlySpan<byte> blockHash, ReadOnlySpan<byte> fileHash)
            {
                return string.Concat(
                    blockIndex.ToString(),
                    ":",
                    Convert.ToHexString(fileHash),
                    ":",
                    Convert.ToHexString(blockHash));
            }

            /// <summary>
            /// FH 未確定のまま BH+BD を探索し、孤児ペイロードとして登録を試みます。
            /// </summary>
            /// <returns>1 件以上登録できた場合 true。</returns>
            bool TryDecodeStandaloneBhBdWithoutFileHeader()
            {
                // FH 未確定時は常に先頭から BH を探す（先行スキップ後のカーソルでは BH+BD only を落とす）。
                var start = state.HeaderReady ? Math.Max(0, warpedCursor) : 0;
                if (start >= leftSamples.Length)
                {
                    return false;
                }

                if (!state.HeaderReady)
                {
                    var (decodedAny, acceptedAny) = DecodeStandaloneBlocksByAnchors(leftSamples, rightSamples, state, tuning);
                    if (decodedAny)
                    {
                        return acceptedAny;
                    }
                }

                var progressed = false;
                var headerCandidates = new[]
                {
                    CreateHeaderOfdm(OfdmCarrierGrid.Sc8Family),
                    CreateHeaderOfdm(OfdmCarrierGrid.Sc24Family)
                };
                var scanStep = Math.Max(1, headerOfdm.SamplesPerOfdmSymbol / 4);

                for (var probe = start; probe + headerOfdm.SamplesPerOfdmSymbol < leftSamples.Length; probe += scanStep)
                {
                    var consumed = false;
                    foreach (var probeHeaderOfdm in headerCandidates)
                    {
                        var bhRsByteLength = GetReedSolomonEncodedLength(BlockHeaderBytes);
                        var bhConvByteLength = GetConvolutionalEncodedLength(bhRsByteLength, HeaderPunctureRate);
                        var bhBitCount = bhConvByteLength * 8;
                        var bhSampleCount = probeHeaderOfdm.SampleCountForBitCount(bhBitCount);
                        if (probe + bhSampleCount > leftSamples.Length)
                        {
                            continue;
                        }

                        if (!TryDecodeHeaderAt(
                                leftSamples,
                                rightSamples,
                                probe,
                                probe,
                                probeHeaderOfdm,
                                bhBitCount,
                                bhBitCount,
                                bhSampleCount,
                                BlockHeaderBytes,
                                bhRsByteLength,
                                BlockHeaderPilot,
                                stereoSplit: false,
                                perSymbolSearchRadius: Math.Max(2, probeHeaderOfdm.SamplesPerOfdmSymbol / 16),
                                out var blockHeader,
                                out var bhEnd,
                                out _,
                                statusBoard: state.StatusBoard,
                                frameKind: CoreFrameKind.Bh))
                        {
                            continue;
                        }

                        try
                        {
                            EnsureHeaderCrc(blockHeader, "standalone block header");
                            var blockIndex = (long)BinaryPrimitives.ReadUInt32BigEndian(blockHeader.AsSpan(BlockHeaderIndexOffset, 4));
                            var blockSize = BinaryPrimitives.ReadInt32BigEndian(blockHeader.AsSpan(BlockHeaderSizeOffset, 4));
                            if (blockSize < 0 || blockSize > DataBlockBytes)
                            {
                                continue;
                            }

                            var expectedHash = blockHeader.AsSpan(BlockHeaderBlockHashOffset, 32).ToArray();
                            var (blockSc, blockModulation) = ReadBlockDataModulation(blockHeader);
                            BeginStandaloneBlock(state, blockHeader);
                            var blockDataOfdm = ResolveDataOfdmFor(blockSc, blockModulation);
                            var blockDataPunctureRate = ResolveDataPunctureRate(blockModulation);
                            var dataCursor = bhEnd;
                            var dataLogical = (long)bhEnd;
                            var padded = DecodeDataBlockSynced(
                                leftSamples,
                                rightSamples,
                                ref dataCursor,
                                ref dataLogical,
                                blockDataOfdm,
                                Math.Max(blockDataOfdm.SamplesPerOfdmSymbol * 2, _profile.SampleRate / 200),
                                expectedBlockHash: expectedHash,
                                payloadLength: blockSize,
                                modulationScheme: blockModulation,
                                tuning: tuning,
                                punctureRate: blockDataPunctureRate,
                                wowLocked: hasTrackedWow,
                                statusBoard: state.StatusBoard,
                                out _,
                                onSoftProgress: null);
                            if (!IsDataBlockAcceptable(padded, expectedHash, blockSize))
                            {
                                continue;
                            }

                            var payload = new byte[blockSize];
                            Buffer.BlockCopy(padded, 0, payload, 0, blockSize);
                            state.DataBlocksDecoded++;
                            RegisterStandaloneBlock(state, blockHeader, payload);

                            warpedCursor = dataCursor;
                            logicalOffset = dataLogical;
                            state.Local++;
                            PersistCursor();
                            PublishStatus(
                                CoreFrameKind.Bd,
                                blockIndex >= 0 && blockIndex <= int.MaxValue ? (int)blockIndex : -1);
                            progressed = true;
                            consumed = true;
                            break;
                        }
                        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException)
                        {
                            continue;
                        }
                    }

                    if (consumed)
                    {
                        probe = Math.Max(probe + scanStep, warpedCursor);
                    }
                }

                return progressed;
            }

            /// <summary>
            /// ブロックハッシュの所有者を登録し、一致する孤児ペイロードがあればスロットへ取り込みます。
            /// </summary>
            /// <param name="blockIndex">所有者となるブロック番号。</param>
            /// <param name="expectedHash">BH に含まれる期待ブロックハッシュ。</param>
            void RegisterHashOwner(int blockIndex, ReadOnlySpan<byte> expectedHash)
            {
                if (blockIndex < 0 || blockIndex >= blockCountReady)
                {
                    return;
                }

                var key = HashToKey(expectedHash);
                state.BlockHashOwners[key] = blockIndex;

                if (state.OrphanPayloadByHash.TryGetValue(key, out var orphanPayload)
                    && !slotAccepted[blockIndex])
                {
                    outputSlots[blockIndex] = orphanPayload;
                    slotAccepted[blockIndex] = true;
                    state.OrphanPayloadByHash.Remove(key);
                    state.OrphanDetailByHash.Remove(key);
                    state.OrphanDataModulationByHash.Remove(key);
                    state.OrphanReceivedAtUtcByHash.Remove(key);
                    state.LastError = $"ORPHAN-RESOLVED hash={key[..Math.Min(12, key.Length)]} BLK-{blockIndex}";
                    return;
                }

                if (slotAccepted[blockIndex])
                {
                    return;
                }

                var suffix = ":" + key;
                var compositeKey = state.OrphanPayloadByHash.Keys.FirstOrDefault(x => x.EndsWith(suffix, StringComparison.Ordinal));
                if (string.IsNullOrWhiteSpace(compositeKey))
                {
                    return;
                }

                if (state.OrphanPayloadByHash.TryGetValue(compositeKey, out var compositePayload))
                {
                    outputSlots[blockIndex] = compositePayload;
                    slotAccepted[blockIndex] = true;
                    state.OrphanPayloadByHash.Remove(compositeKey);
                    state.OrphanDetailByHash.Remove(compositeKey);
                    state.OrphanDataModulationByHash.Remove(compositeKey);
                    state.OrphanReceivedAtUtcByHash.Remove(compositeKey);
                    state.LastError = $"ORPHAN-RESOLVED key={compositeKey[..Math.Min(12, compositeKey.Length)]} BLK-{blockIndex}";
                }
            }

            /// <summary>
            /// ペイロードの SHA-256 から既知のブロック所有者番号を解決します。
            /// </summary>
            /// <param name="payload">照合対象のブロックペイロード。</param>
            /// <param name="ownerBlock">見つかったブロック番号。失敗時は -1。</param>
            /// <returns>所有者が見つかった場合 true。</returns>
            bool TryResolveOwnerByPayloadHash(byte[] payload, out int ownerBlock)
            {
                ownerBlock = -1;
                var key = HashToKey(Hash.ComputeSha256(payload));
                if (state.BlockHashOwners.TryGetValue(key, out var block)
                    && block >= 0
                    && block < blockCountReady)
                {
                    ownerBlock = block;
                    return true;
                }

                return false;
            }

            /// <summary>
            /// 親 FH 未確定のブロックペイロードを孤児エントリとして保持します。
            /// </summary>
            /// <param name="payload">保持するブロックデータ。</param>
            /// <param name="detail">履歴／診断用の説明文字列。</param>
            /// <param name="blockIndex">ブロック番号。</param>
            /// <param name="blockHash">ブロックハッシュ（SHA-256）。</param>
            /// <param name="fileHash">ファイル全体ハッシュ（SHA-256）。</param>
            /// <param name="dataModulation">データ部変調方式 4 バイト。</param>
            void SaveOrphanPayload(
                byte[] payload,
                string detail,
                long blockIndex,
                ReadOnlySpan<byte> blockHash,
                ReadOnlySpan<byte> fileHash,
                byte[] dataModulation)
            {
                var key = BuildBlockHeaderIdentityKey(blockIndex, blockHash, fileHash);
                state.OrphanPayloadByHash[key] = payload;
                state.OrphanDetailByHash[key] = detail;
                state.OrphanDataModulationByHash[key] = dataModulation is { Length: 4 }
                    ? dataModulation.ToArray()
                    : new byte[4];
                state.OrphanReceivedAtUtcByHash[key] = DateTime.UtcNow;
                state.LastError = $"ORPHAN hash={key[..Math.Min(12, key.Length)]} {detail}";
            }

            for (var pass = state.Pass; pass < _profile.BlockInterleaveFactor; pass++)
            {
                var (passSc, passModBase) = ResolveInterleavePassModulation(
                    pass,
                    _profile.ActiveSubcarriers,
                    _profile.ModulationScheme);
                headerOfdm = CreateHeaderOfdm(OfdmConfig.ResolveCarrierGrid(passSc));
                var passDataOfdm = CreateDataOfdm(passSc, passModBase);
                var passMaxBdSamples = DataPacketSamples(
                    passDataOfdm,
                    DataBlockBytes,
                    _profile.ChannelMode,
                    passModBase);
                var passFhPacketSamples = HeaderPacketSamples(
                    headerOfdm, FileHeaderBytes, _profile.FileHeaderUnmodulatedSamples);
                var passBhPacketSamples = HeaderPacketSamples(
                    headerOfdm, BlockHeaderBytes, _profile.BlockHeaderUnmodulatedSamples);

                /// <summary>
                /// 現カーソル以降で BH 手前の無変調区間の終端を探し、そこから次の有効 BH 開始位置を求めます。
                /// </summary>
                /// <param name="cursor">探索開始のワープカーソル。</param>
                /// <param name="logical">探索開始の論理サンプル位置。</param>
                /// <param name="nextCursor">見つかった BH の無変調区間先頭カーソル。</param>
                /// <param name="nextLogical">見つかった BH の無変調区間先頭の論理位置。</param>
                /// <returns>探索結果。範囲がまだ届いていなければ NeedMoreSamples。</returns>
                /// <remarks>全位置でヘッダー復号を試すと 1 回の失敗で数十分かかるため、無変調区間の検出で候補を絞る。</remarks>
                BlockHeaderSeekResult SeekNextBlockHeaderStart(int cursor, long logical, out int nextCursor, out long nextLogical)
                {
                    nextCursor = cursor;
                    nextLogical = logical;
                    var symbolLength = headerOfdm.SamplesPerOfdmSymbol;
                    var scanStart = Math.Max(0, cursor + symbolLength);
                    var nominalRange = passBhPacketSamples + passMaxBdSamples + passBhPacketSamples + (symbolLength * 2);
                    var scanEnd = cursor + nominalRange + (int)(nominalRange * MaxDriftRate);
                    var available = Math.Min(leftSamples.Length, scanEnd);
                    var rangeComplete = available >= scanEnd || !allowIncomplete;
                    if (available - scanStart < symbolLength * 8)
                    {
                        return rangeComplete ? BlockHeaderSeekResult.NotFound : BlockHeaderSeekResult.NeedMoreSamples;
                    }

                    var detector = CreateBlockHeaderAnchorDetector();
                    var scan = leftSamples.AsSpan(scanStart, available - scanStart);
                    while (detector.TryAdvance(scan, out var anchor))
                    {
                        var bhStart = scanStart + anchor;
                        var probeHeaderOfdm = headerOfdm;
                        var probeCursor = bhStart;
                        var probeLogical = logical + (bhStart - cursor);
                        try
                        {
                            var probeHeader = DecodeHeaderPacketSyncedTryingGrids(
                                ref probeHeaderOfdm,
                                leftSamples,
                                rightSamples,
                                ref probeCursor,
                                ref probeLogical,
                                BlockHeaderBytes,
                                BlockHeaderPilot,
                                fineRadius,
                                statusBoard: null,
                                frameKind: CoreFrameKind.Bh);
                            EnsureHeaderCrc(probeHeader, "block header resync probe");
                            var blockSize = BinaryPrimitives.ReadInt32BigEndian(probeHeader.AsSpan(BlockHeaderSizeOffset, 4));
                            if (blockSize < 0 || blockSize > DataBlockBytes)
                            {
                                continue;
                            }

                            // 呼び出し側は無変調区間をずれ率換算で読み飛ばしてから BH を復号するので、その分だけ手前を返す
                            var skip = DriftAdjustedSkip(_profile.BlockHeaderUnmodulatedSamples);
                            nextCursor = Math.Max(0, bhStart - skip);
                            nextLogical = logical + (nextCursor - cursor);
                            return BlockHeaderSeekResult.Found;
                        }
                        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException)
                        {
                            continue;
                        }
                    }

                    return rangeComplete ? BlockHeaderSeekResult.NotFound : BlockHeaderSeekResult.NeedMoreSamples;
                }

                var order = GetBlockEmissionOrder(blockCountReady, pass);
                var localStart = pass == state.Pass ? state.Local : 0;
                for (var local = localStart; local < order.Length; local++)
                {
                    var expectedBlockIndex = order[local];

                    /// <summary>
                    /// 現ブロックをエラー扱いにし、進捗カーソルとステータスを更新します。
                    /// </summary>
                    /// <param name="message">LastError に設定するエラー内容。</param>
                    void MarkBlockError(string message)
                    {
                        state.AcceptedBlockCount = 0;
                        for (var i = 0; i < slotAccepted.Length; i++)
                        {
                            if (slotAccepted[i])
                            {
                                state.AcceptedBlockCount++;
                            }
                        }

                        if (expectedBlockIndex >= 0
                            && expectedBlockIndex < slotAccepted.Length
                            && !slotAccepted[expectedBlockIndex])
                        {
                            state.BlockBdOutcomeByIndex[expectedBlockIndex] = false;
                        }

                        state.LastError = message;
                        // Local は for の local++ に任せる（ここで +1 すると1ブロック飛ばす）。
                        state.Pass = pass;
                        state.Local = local + 1;
                        state.ResyncedAtBlockHeader = false;
                        PersistCursor();
                        PublishStatus(CoreFrameKind.Bd, expectedBlockIndex);
                    }

                    if (state.PendingBlockResync)
                    {
                        var seek = SeekNextBlockHeaderStart(warpedCursor, logicalOffset, out var seekCursor, out var seekLogical);
                        if (seek == BlockHeaderSeekResult.NeedMoreSamples)
                        {
                            state.Pass = pass;
                            state.Local = local;
                            return NeedMoreOrFail();
                        }

                        if (state.AwaitingReread && seek == BlockHeaderSeekResult.NotFound)
                        {
                            // 再生し直し待ちの無音・巻き戻し中は NG を付けずに読み進める（探索範囲が重なるよう BH+BD 分だけ進める）
                            state.Pass = pass;
                            state.Local = local;
                            if (!allowIncomplete)
                            {
                                PersistCursor();
                                state.LastError = $"Missing decoded block {Array.FindIndex(slotAccepted, x => !x)}.";
                                return ProgressiveDecodeStatus.Failed;
                            }

                            var advance = Math.Min(passBhPacketSamples + passMaxBdSamples, Math.Max(0, leftSamples.Length - warpedCursor));
                            warpedCursor += advance;
                            logicalOffset += advance;
                            return NeedMoreOrFail();
                        }

                        state.PendingBlockResync = false;
                        state.AwaitingReread = false;
                        var fallbackAdvance = state.ResyncFallbackAdvance;
                        var fallbackLogicalAdvance = state.ResyncFallbackLogicalAdvance;
                        state.ResyncFallbackAdvance = 0;
                        state.ResyncFallbackLogicalAdvance = 0;
                        if (seek == BlockHeaderSeekResult.Found)
                        {
                            warpedCursor = seekCursor;
                            logicalOffset = seekLogical;
                            state.ResyncedAtBlockHeader = true;
                        }
                        else if (fallbackAdvance > 0 && warpedCursor + fallbackAdvance <= leftSamples.Length)
                        {
                            // 無変調区間が見つからない（検出しにくい録音）ときは、シンボル追従で読み終えた BD 末尾から BH を読む
                            warpedCursor += fallbackAdvance;
                            logicalOffset += fallbackLogicalAdvance;
                        }
                        else if (warpedCursor + headerOfdm.SamplesPerOfdmSymbol <= leftSamples.Length)
                        {
                            warpedCursor += headerOfdm.SamplesPerOfdmSymbol;
                            logicalOffset += headerOfdm.SamplesPerOfdmSymbol;
                        }
                    }

                    // 探し直しで見つけた位置は BH の手前なので、途中 FH の位置に当たっても FH は読まない
                    var expectMidFileHeader = local > 0
                        && (local % FileHeaderRepeatIntervalBlocks) == 0
                        && !state.ResyncedAtBlockHeader;
                    var minForBlock = passBhPacketSamples + headerOfdm.SamplesPerOfdmSymbol;
                    if (expectMidFileHeader)
                    {
                        minForBlock += passFhPacketSamples;
                    }

                    if (leftSamples.Length - warpedCursor < minForBlock)
                    {
                        state.Pass = pass;
                        state.Local = local;
                        return NeedMoreOrFail();
                    }
                    // BD 待ちで戻すときは、途中 FH を含むこのブロックの先頭まで戻す（BH 分だけでは途中 FH の途中から読み直して失敗する）
                    var blockStartCursor = warpedCursor;
                    var blockStartLogical = logicalOffset;
                    var blockStartLocal = local;
                    var dataStartCursor = -1;
                    var dataStartLogical = 0L;
                    try
                    {
                        if (expectMidFileHeader)
                        {
                            PublishStatus(CoreFrameKind.Fh, blockIndex: -1);
                            SkipDriftAdjustedPreamble(_profile.FileHeaderUnmodulatedSamples);
                            // 途中 FH はモノラル固定。ここでワウ再推定するとステレオ BD のロックが崩れる。
                            var midFh = DecodeHeaderPacketSyncedTryingGrids(
                                ref headerOfdm,
                                leftSamples,
                                rightSamples,
                                ref warpedCursor,
                                ref logicalOffset,
                                FileHeaderBytes,
                                FileHeaderPilot,
                                fineRadius,
                                statusBoard: state.StatusBoard,
                                frameKind: CoreFrameKind.Fh);
                            state.HeaderRsDecodeCount++;
                            EnsureHeaderCrc(midFh, "mid file header");
                        }

                        SkipDriftAdjustedPreamble(_profile.BlockHeaderUnmodulatedSamples);
                        if (!tuning.AdaptiveWowOnlyOnFileHeaderBoundaries)
                        {
                            ApplyAdaptiveWowCorrectionPair();
                        }

                        // 再受信中は前回の NG を外す（BH が失敗すれば MarkBlockError で NG に戻る）
                        var clearedNgIndex = -1;
                        if (state.BlockBdOutcomeByIndex.TryGetValue(expectedBlockIndex, out var previousOutcome) && !previousOutcome)
                        {
                            state.BlockBdOutcomeByIndex.Remove(expectedBlockIndex);
                            clearedNgIndex = expectedBlockIndex;
                        }

                        // BH 復号前にメーターを正しいブロックへ（同期探索中も進捗が見えるようにする）
                        PublishStatus(CoreFrameKind.Bh, expectedBlockIndex);
                        var blockHeader = DecodeHeaderPacketSyncedTryingGrids(
                            ref headerOfdm,
                            leftSamples,
                            rightSamples,
                            ref warpedCursor,
                            ref logicalOffset,
                            BlockHeaderBytes,
                            BlockHeaderPilot,
                            fineRadius,
                            statusBoard: state.StatusBoard,
                            frameKind: CoreFrameKind.Bh);
                        state.HeaderRsDecodeCount++;
                        EnsureHeaderCrc(blockHeader, "block header");
                        PublishStatus(CoreFrameKind.Bh, expectedBlockIndex);

                        var blockIndex = (long)BinaryPrimitives.ReadUInt32BigEndian(blockHeader.AsSpan(BlockHeaderIndexOffset, 4));
                        var blockSize = BinaryPrimitives.ReadInt32BigEndian(blockHeader.AsSpan(BlockHeaderSizeOffset, 4));
                        if (blockSize < 0 || blockSize > DataBlockBytes)
                        {
                            throw new InvalidDataException($"Invalid block size {blockSize}.");
                        }

                        var ownerKnown = blockIndex >= 0 && blockIndex < blockCountReady;
                        var ownerBlockIndex = ownerKnown ? (int)blockIndex : -1;
                        var expectedHash = blockHeader.AsSpan(BlockHeaderBlockHashOffset, 32).ToArray();
                        var fileHashInBlockHeader = blockHeader.AsSpan(BlockHeaderFileHashOffset, FileHashBytes).ToArray();
                        if (string.IsNullOrWhiteSpace(state.ReceivedFileHashHex))
                        {
                            state.ReceivedFileHashHex = Convert.ToHexString(fileHashInBlockHeader);
                        }

                        var blockHeaderIdentity = BuildBlockHeaderIdentityKey(blockIndex, expectedHash, fileHashInBlockHeader);
                        var blockDataModulation = new byte[4]
                        {
                            blockHeader[8],
                            blockHeader[9],
                            blockHeader[10],
                            blockHeader[11]
                        };
                        if (ownerKnown)
                        {
                            if (state.BlockHeaderIdentityByIndex.TryGetValue(ownerBlockIndex, out var knownIdentity)
                                && !string.Equals(knownIdentity, blockHeaderIdentity, StringComparison.Ordinal))
                            {
                                ownerKnown = false;
                                ownerBlockIndex = -1;
                                state.LastError =
                                    $"BH-MISMATCH index={blockIndex} (fileHash+blockHash+blockNo mismatch)";
                            }
                        }

                        if (ownerKnown && ownerBlockIndex != expectedBlockIndex)
                        {
                            // 途中 FH から読み始めた／ブロックを丸ごと失った場合は、送信順の位置を BH の番号へ合わせる（未受信分を NG にしない・途中 FH の位置を保つ）
                            var ownerLocal = Array.IndexOf(order, ownerBlockIndex);
                            if (ownerLocal > local)
                            {
                                local = ownerLocal;
                                expectedBlockIndex = ownerBlockIndex;
                            }
                        }

                        if (clearedNgIndex >= 0
                            && clearedNgIndex != expectedBlockIndex
                            && !state.BlockBdOutcomeByIndex.ContainsKey(clearedNgIndex))
                        {
                            state.BlockBdOutcomeByIndex[clearedNgIndex] = false;
                        }

                        if (ownerKnown)
                        {
                            RegisterHashOwner(ownerBlockIndex, expectedHash);
                            state.BlockDataModulationByIndex[ownerBlockIndex] = blockDataModulation;
                            state.BlockExpectedHashByIndex[ownerBlockIndex] = expectedHash;
                            state.BlockSizeByIndex[ownerBlockIndex] = blockSize;
                            state.BlockHeaderIdentityByIndex[ownerBlockIndex] = blockHeaderIdentity;
                        }

                        var (blockSc, blockModulation) = ReadBlockDataModulation(blockHeader);
                        state.DetectedDataSubcarriers = blockSc;
                        state.DetectedModulationScheme = blockModulation;
                        var blockDataOfdm = ResolveDataOfdmFor(blockSc, blockModulation);
                        var blockDataPunctureRate = ResolveDataPunctureRate(blockModulation);
                        PublishStatus(CoreFrameKind.Bd, expectedBlockIndex);

                        var dataSamplesNeeded = DataPacketSamples(
                            blockDataOfdm,
                            blockSize,
                            _profile.ChannelMode,
                            blockModulation);
                        if (allowIncomplete)
                        {
                            // ワウや速度の残差で BD は公称長より伸び得る。末尾が欠けたまま試すと失敗確定になるので余裕を待つ
                            dataSamplesNeeded += (dataSamplesNeeded / 50) + (blockDataOfdm.SamplesPerOfdmSymbol * 8);
                        }

                        if (leftSamples.Length - warpedCursor < dataSamplesNeeded)
                        {
                            if (allowIncomplete && HasSignalLossInDataBlock(leftSamples, warpedCursor))
                            {
                                // BD の途中で信号が消えた → 公称長を待たずに NG にし、BD 先頭から次の BH を待つ（見つかるまで後続を NG にしない）
                                state.PendingBlockResync = true;
                                state.AwaitingReread = true;
                                state.ResyncFallbackAdvance = 0;
                                state.ResyncFallbackLogicalAdvance = 0;
                                MarkBlockError(CoreText.BlockSignalLost(expectedBlockIndex));
                                continue;
                            }

                            warpedCursor = blockStartCursor;
                            logicalOffset = blockStartLogical;
                            state.Pass = pass;
                            state.Local = blockStartLocal;
                            return NeedMoreOrFail();
                        }

                        dataStartCursor = warpedCursor;
                        dataStartLogical = logicalOffset;
                        var padded = DecodeDataBlockSynced(
                            leftSamples,
                            rightSamples,
                            ref warpedCursor,
                            ref logicalOffset,
                            blockDataOfdm,
                            Math.Max(blockDataOfdm.SamplesPerOfdmSymbol * 2, _profile.SampleRate / 200),
                            expectedBlockHash: expectedHash,
                            payloadLength: blockSize,
                            modulationScheme: blockModulation,
                            tuning: tuning,
                            punctureRate: blockDataPunctureRate,
                            wowLocked: hasTrackedWow,
                            statusBoard: state.StatusBoard,
                            out var diag,
                            onSoftProgress: frac => PublishStatus(
                                CoreFrameKind.Bd,
                                expectedBlockIndex,
                                blockFraction: frac));
                        state.DataBlocksDecoded++;
                        state.DataTotalAttempts += diag.TotalAttempts;
                        if (diag.FallbackUsed)
                        {
                            state.DataFallbackUsed++;
                        }

                        if (traceDataErrors)
                        {
                            Console.WriteLine(
                                $"[DATA-DIAG] pass={pass} block={expectedBlockIndex} size={blockSize} hardOK={diag.HardMatchSucceeded} softOK={diag.SoftMatchSucceeded} fallback={diag.FallbackUsed} startDelta={diag.StartDeltaSamples} attempts={diag.TotalAttempts}");
                        }

                        var acceptable = IsDataBlockAcceptable(padded, expectedHash, blockSize);
                        if (!acceptable)
                        {
                            // 壊れた BD ではシンボル追従が流れてカーソルがずれ得るので、次の BH は無変調区間で探し直す
                            // 欠落で BD が公称長より短いと BD 末尾は次の BH を越えるので、BD 先頭から探す
                            state.PendingBlockResync = true;
                            state.ResyncFallbackAdvance = warpedCursor - dataStartCursor;
                            state.ResyncFallbackLogicalAdvance = logicalOffset - dataStartLogical;
                            warpedCursor = dataStartCursor;
                            logicalOffset = dataStartLogical;
                        }
                        else
                        {
                            state.DataBlocksAccepted++;
                            if (diag.HardMatchSucceeded)
                            {
                                state.DataAcceptedViaViterbi++;
                            }

                            if (diag.SoftMatchSucceeded)
                            {
                                state.DataAcceptedViaTurbo++;
                            }
                        }

                        var payload = new byte[blockSize];
                        Buffer.BlockCopy(padded, 0, payload, 0, blockSize);
                        var effectiveBlockIndex = ownerKnown ? ownerBlockIndex : expectedBlockIndex;
                        var acceptedForStatus = acceptable && ownerKnown;
                        if (acceptable && ownerKnown)
                        {
                            outputSlots[ownerBlockIndex] = payload;
                            slotAccepted[ownerBlockIndex] = true;
                            state.BlockBdOutcomeByIndex[ownerBlockIndex] = true;
                        }
                        else if (acceptable)
                        {
                            SaveOrphanPayload(
                                payload,
                                CoreText.OrphanBlockDetail(blockIndex, pass, local),
                                blockIndex,
                                expectedHash,
                                fileHashInBlockHeader,
                                blockDataModulation);
                        }
                        else if (!acceptable)
                        {
                            if (TryResolveOwnerByPayloadHash(payload, out var resolvedOwner))
                            {
                                outputSlots[resolvedOwner] = payload;
                                slotAccepted[resolvedOwner] = true;
                                state.BlockDataModulationByIndex[resolvedOwner] = blockDataModulation;
                                state.BlockExpectedHashByIndex[resolvedOwner] = expectedHash;
                                state.BlockSizeByIndex[resolvedOwner] = blockSize;
                                state.BlockBdOutcomeByIndex[resolvedOwner] = true;
                                effectiveBlockIndex = resolvedOwner;
                                acceptedForStatus = true;
                                state.LastError =
                                    CoreText.OrphanResolvedByHash(resolvedOwner, pass, local);
                            }
                            else if (ownerKnown)
                            {
                                // BH は成功したが BD が不一致 → 当該ブロックは NG（再読込で前回 OK のブロックは OK のまま）。
                                if (!slotAccepted[ownerBlockIndex])
                                {
                                    state.BlockBdOutcomeByIndex[ownerBlockIndex] = false;
                                }

                                state.LastError =
                                    CoreText.BlockBdFailed(ownerBlockIndex, pass, local);
                                effectiveBlockIndex = ownerBlockIndex;
                            }
                            else
                            {
                                // BD 失敗かつ親不明は不明ブロックに残さない（OK ペイロードのみ孤立登録）。
                                state.LastError =
                                    CoreText.BlockBdFailedOwnerUnknown(blockIndex, pass, local);
                            }
                        }

                        state.Pass = pass;
                        state.Local = local + 1;
                        state.ResyncedAtBlockHeader = false;
                        PersistCursor();

                        state.AcceptedBlockCount = 0;
                        for (var i = 0; i < slotAccepted.Length; i++)
                        {
                            if (slotAccepted[i])
                            {
                                state.AcceptedBlockCount++;
                            }
                        }

                        if (acceptedForStatus)
                        {
                            state.LastError = null;
                        }

                        // 完了ブロックは局所メーターを満タン寄りに（次ブロックへ進む前に UI が追いつく）。
                        PublishStatus(
                            CoreFrameKind.Bd,
                            effectiveBlockIndex,
                            blockFraction: acceptedForStatus ? 1.0 : 0.0);
                    }
                    catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException)
                    {
                        state.PendingBlockResync = true;
                        if (dataStartCursor >= 0)
                        {
                            state.ResyncFallbackAdvance = Math.Max(0, warpedCursor - dataStartCursor);
                            state.ResyncFallbackLogicalAdvance = Math.Max(0L, logicalOffset - dataStartLogical);
                            warpedCursor = dataStartCursor;
                            logicalOffset = dataStartLogical;
                        }

                        MarkBlockError(CoreText.BlockDecodeError(expectedBlockIndex, ex.Message));
                        continue;
                    }
                }

                state.Pass = pass + 1;
                state.Local = 0;
                PersistCursor();
            }

            if (state.PendingBlockResync && state.ResyncFallbackAdvance > 0
                && warpedCursor + state.ResyncFallbackAdvance <= leftSamples.Length)
            {
                // 最後のブロックが NG ならカーソルは BD 先頭にあるので、末尾 FH は BD 末尾から読む
                warpedCursor += state.ResyncFallbackAdvance;
                logicalOffset += state.ResyncFallbackLogicalAdvance;
            }

            state.PendingBlockResync = false;
            state.ResyncFallbackAdvance = 0;
            state.ResyncFallbackLogicalAdvance = 0;
            try
            {
                if (warpedCursor + headerOfdm.SamplesPerOfdmSymbol < leftSamples.Length)
                {
                    SkipDriftAdjustedPreamble(_profile.FileHeaderUnmodulatedSamples);
                    // 末尾 FH でもワウ再推定しない（ステレオ受信中の mono ヘッダー誤ロック防止）。
                    var endFh = DecodeHeaderPacketSyncedTryingGrids(
                        ref headerOfdm,
                        leftSamples,
                        rightSamples,
                        ref warpedCursor,
                        ref logicalOffset,
                        FileHeaderBytes,
                        FileHeaderPilot,
                        fineRadius,
                        statusBoard: state.StatusBoard,
                        frameKind: CoreFrameKind.Fh);
                    state.HeaderRsDecodeCount++;
                    EnsureHeaderCrc(endFh, "trailing file header");
                }
            }
            catch (InvalidDataException)
            {
            }

            var output = new byte[fileSizeReady];
            var writeOffset = 0;
            for (var i = 0; i < blockCountReady; i++)
            {
                if (outputSlots[i] is null)
                {
                    state.LastError = $"Missing decoded block {i}.";
                    if (allowIncomplete)
                    {
                        // 受信を続けている間は、テープを再生し直したときに欠けたブロックを受け直せるよう、送信順の先頭から BH を探し直す
                        state.Pass = 0;
                        state.Local = 0;
                        state.PendingBlockResync = true;
                        state.AwaitingReread = true;
                    }

                    PersistCursor();
                    return ProgressiveDecodeStatus.Failed;
                }

                var payload = outputSlots[i]!;
                if (writeOffset + payload.Length > output.Length)
                {
                    state.LastError = "Decoded payload exceeds file size.";
                    return ProgressiveDecodeStatus.Failed;
                }

                Buffer.BlockCopy(payload, 0, output, writeOffset, payload.Length);
                writeOffset += payload.Length;
            }

            if (writeOffset != fileSizeReady)
            {
                state.LastError = $"Decoded size mismatch: got {writeOffset}, expected {fileSizeReady}.";
                return ProgressiveDecodeStatus.Failed;
            }

            state.CompletedFile = output;
            state.Completed = true;
            state.LastError = null;
            PersistCursor();
            PublishStatus(CoreFrameKind.Fh, blockIndex: -1);
            state.StatusBoard.Complete(faulted: false);
            return ProgressiveDecodeStatus.Completed;
        }
        catch (InvalidDataException ex)
        {
            if (allowIncomplete)
            {
                var remaining = leftSamples.Length - warpedCursor;
                var minContinue = Math.Min(fhPacketSamples, bhPacketSamplesBase) + headerOfdm.SamplesPerOfdmSymbol;
                if (remaining < minContinue)
                {
                    return NeedMoreOrFail();
                }
            }

            state.LastError = ex.Message;
            PersistCursor();
            return ProgressiveDecodeStatus.Failed;
        }
        catch (Exception ex)
        {
            state.LastError = ex.Message;
            PersistCursor();
            return ProgressiveDecodeStatus.Failed;
        }
    }

    /// <summary>
    /// 追跡中のワウパラメータでバッファを補正した新規配列に差し替えます（元バッファは破壊しない）。
    /// </summary>
    /// <param name="headerOfdm">ワウ補正に使うヘッダー用 OFDM 生成器。</param>
    /// <param name="leftSamples">補正対象の左チャネル PCM（参照差し替えあり）。</param>
    /// <param name="rightSamples">補正対象の右チャネル PCM（参照差し替えあり）。</param>
    /// <param name="wow">適用するワウ量・ワウ位相・フラッター位相。</param>
    /// <param name="streamSampleBase">ストリーム先頭からの論理サンプル基準位置。</param>
    /// <param name="useSegmentModel">区間補正モデルを使うか（false なら全体補正）。</param>
    private void ApplyTrackedWowToBuffers(
        OfdmGenerator headerOfdm,
        ref Complex[] leftSamples,
        ref Complex[] rightSamples,
        (double Amount, double WowPhase, double FlutterPhase) wow,
        long streamSampleBase,
        bool useSegmentModel)
    {
        if (!useSegmentModel && streamSampleBase == 0)
        {
            leftSamples = headerOfdm.CorrectWowFlutterWithParams(
                leftSamples,
                wow.Amount,
                wow.WowPhase,
                wow.FlutterPhase);
            if (_profile.ChannelMode == ChannelMode.Stereo && rightSamples.Length > 0)
            {
                rightSamples = headerOfdm.CorrectWowFlutterWithParams(
                    rightSamples,
                    wow.Amount,
                    wow.WowPhase,
                    wow.FlutterPhase);
            }

            return;
        }

        var left = (Complex[])leftSamples.Clone();
        headerOfdm.CorrectWowFlutterSegmentInPlace(
            left,
            0,
            left.Length,
            wow.Amount,
            wow.WowPhase,
            wow.FlutterPhase,
            streamSampleBase);
        leftSamples = left;

        if (_profile.ChannelMode == ChannelMode.Stereo && rightSamples.Length > 0)
        {
            var right = (Complex[])rightSamples.Clone();
            headerOfdm.CorrectWowFlutterSegmentInPlace(
                right,
                0,
                right.Length,
                wow.Amount,
                wow.WowPhase,
                wow.FlutterPhase,
                streamSampleBase);
            rightSamples = right;
        }
    }

    /// <summary>
    /// 指定したサブキャリア数と変調方式でデータ部 OFDM 生成器を作成します。
    /// </summary>
    /// <param name="activeSubcarriers">アクティブサブキャリア数。</param>
    /// <param name="modulationScheme">データ部の変調方式。</param>
    /// <returns>データ部変調用に構成した OFDM 生成器。</returns>
    private OfdmGenerator CreateDataOfdm(int activeSubcarriers, ModulationScheme modulationScheme)
    {
        var grid = OfdmConfig.ResolveCarrierGrid(activeSubcarriers);
        var fftSize = OfdmConfig.ResolveFftSize(activeSubcarriers, _profile.ChannelMode);
        var config = new OfdmConfig(
            fftSize: fftSize,
            activeSubcarriers: activeSubcarriers,
            cyclicPrefixLength: _profile.DataCyclicPrefixLength,
            ofdmSymbolCount: 1,
            modulationScheme: modulationScheme,
            channelMode: _profile.ChannelMode,
            pilotSpacing: 8,
            stereoFrequencyShiftBins: _profile.StereoFrequencyShiftBins,
            sampleRate: _profile.SampleRate,
            randomSeed: _profile.RandomSeed,
            carrierGrid: grid);

        return new OfdmGenerator(config);
    }

    /// <summary>
    /// ワウ補正をかけないまま、先頭 FH が想定位置で復号できるかを試します。
    /// </summary>
    /// <param name="leftSamples">L PCM（先頭が送信先頭に揃っていること）。</param>
    /// <param name="rightSamples">R PCM（モノラル時は空）。</param>
    /// <param name="headerOfdm">ヘッダー用 OFDM 生成器。</param>
    /// <returns>FH の復号と CRC 検査に通った場合 true。</returns>
    /// <remarks>実テープのワウは固定周波数のモデルに合わず探索が空振りするため、そのまま読めるなら高価な探索を省く。</remarks>
    private bool CanDecodeOpeningFileHeaderAsIs(
        Complex[] leftSamples,
        Complex[] rightSamples,
        OfdmGenerator headerOfdm)
    {
        // ヘッダーの周波数グリッドはデータ部の SC 族に合わせてあり、受信側では分からないので両方試す
        return CanDecodeOpeningFileHeaderAsIsOnGrid(leftSamples, rightSamples, headerOfdm)
            || CanDecodeOpeningFileHeaderAsIsOnGrid(
                leftSamples,
                rightSamples,
                CreateHeaderOfdm(AlternateCarrierGrid(headerOfdm.CarrierGrid)));
    }

    /// <summary>
    /// 指定グリッドのヘッダー OFDM で、ワウ補正をかけないまま先頭 FH が想定位置で復号できるかを試します。
    /// </summary>
    /// <param name="leftSamples">L PCM（先頭が送信先頭に揃っていること）。</param>
    /// <param name="rightSamples">R PCM（モノラル時は空）。</param>
    /// <param name="headerOfdm">試すグリッドのヘッダー用 OFDM 生成器。</param>
    /// <returns>FH の復号と CRC 検査に通った場合 true。</returns>
    private bool CanDecodeOpeningFileHeaderAsIsOnGrid(
        Complex[] leftSamples,
        Complex[] rightSamples,
        OfdmGenerator headerOfdm)
    {
        var expectedFhStart =
            _profile.LeadingSilenceSamples
            + _profile.UnmodulatedPreambleSamples
            + _profile.FileHeaderUnmodulatedSamples;
        var rsByteLength = GetReedSolomonEncodedLength(FileHeaderBytes);
        var bitCount = GetConvolutionalEncodedLength(rsByteLength, HeaderPunctureRate) * 8;
        var sampleCount = headerOfdm.SampleCountForBitCount(bitCount);
        var searchRadius = Math.Max(2, headerOfdm.SamplesPerOfdmSymbol / 8);
        if (leftSamples.Length < expectedFhStart + sampleCount + (searchRadius * 4))
        {
            return false;
        }

        var stereo = rightSamples.Length >= leftSamples.Length && rightSamples.Length > 0;
        if (!TryDecodeHeaderAt(
                leftSamples,
                stereo ? rightSamples : Array.Empty<Complex>(),
                expectedFhStart,
                logicalOffset: expectedFhStart,
                headerOfdm,
                bitCount,
                bitCount,
                sampleCount,
                FileHeaderBytes,
                rsByteLength,
                FileHeaderPilot,
                stereoSplit: false,
                perSymbolSearchRadius: searchRadius,
                out var payload,
                out _))
        {
            return false;
        }

        try
        {
            EnsureHeaderCrc(payload, "file header");
            return true;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    /// <summary>
    /// 先頭 FH の同期成功を指標にワウパラメータを探索します。
    /// プリアンブル相関が LPF 等で崩れる場合のフォールバックです。
    /// prefix Correct で粗い位置を掴み、最終適用と同じ全波形 Correct で精密化します。
    /// </summary>
    /// <param name="leftSamples">探索対象の左チャネル PCM。</param>
    /// <param name="rightSamples">探索対象の右チャネル PCM。</param>
    /// <param name="headerOfdm">FH 同期・ワウ評価に使うヘッダー OFDM。</param>
    /// <param name="onProgress">探索進捗（完了数, 総数）の通知コールバック。</param>
    /// <returns>推定したワウ量・位相。見つからなければ null。</returns>
    private (double Amount, double WowPhase, double FlutterPhase)? TryEstimateWowByOpeningFileHeader(
        Complex[] leftSamples,
        Complex[] rightSamples,
        OfdmGenerator headerOfdm,
        Action<int, int>? onProgress = null)
    {
        var fhDataSamples = HeaderPacketSamples(headerOfdm, FileHeaderBytes, unmodulatedSamples: 0);
        var expectedFhStart =
            _profile.LeadingSilenceSamples
            + _profile.UnmodulatedPreambleSamples
            + _profile.FileHeaderUnmodulatedSamples;
        var prefixLen = Math.Min(
            leftSamples.Length,
            expectedFhStart + fhDataSamples + headerOfdm.SamplesPerOfdmSymbol * 8);
        if (prefixLen < expectedFhStart + fhDataSamples)
        {
            return null;
        }

        var rsByteLength = GetReedSolomonEncodedLength(FileHeaderBytes);
        var convByteLength = GetConvolutionalEncodedLength(rsByteLength, HeaderPunctureRate);
        var bitCount = convByteLength * 8;
        var sampleCount = headerOfdm.SampleCountForBitCount(bitCount);
        var bhRsByteLength = GetReedSolomonEncodedLength(BlockHeaderBytes);
        var bhConvByteLength = GetConvolutionalEncodedLength(bhRsByteLength, HeaderPunctureRate);
        var bhBitCount = bhConvByteLength * 8;
        var bhSampleCount = headerOfdm.SampleCountForBitCount(bhBitCount);
        var sampleRate = Math.Max(1, _profile.SampleRate);
        var searchRadius = Math.Max(2, headerOfdm.SamplesPerOfdmSymbol / 8);
        var stereo = rightSamples.Length >= leftSamples.Length && rightSamples.Length > 0;

        var headerNeedLen = Math.Min(
            leftSamples.Length,
            expectedFhStart
            + sampleCount
            + (searchRadius * 4)
            + _profile.BlockHeaderUnmodulatedSamples
            + bhSampleCount
            + (searchRadius * 4)
            + (headerOfdm.SamplesPerOfdmSymbol * 32));
        var maxDataOfdm = CreateDataOfdm(16, ModulationScheme.Bpsk);
        var maxBdSamples = DataPacketSamples(
            maxDataOfdm,
            DataBlockBytes,
            ChannelMode.Mono,
            ModulationScheme.Bpsk);
        var dataNeedLen = Math.Min(
            leftSamples.Length,
            headerNeedLen
            + ((_profile.BlockHeaderUnmodulatedSamples + bhSampleCount + maxBdSamples) * 2)
            + Math.Max(maxDataOfdm.SamplesPerOfdmSymbol * 16, _profile.SampleRate / 25));

        var workLeft = new Complex[dataNeedLen];
        var workRight = stereo ? new Complex[dataNeedLen] : Array.Empty<Complex>();
        /// <summary>
        /// 並列探索用に、スレッドローカルの L/R 作業バッファとヘッダー OFDM 生成器を作ります。
        /// </summary>
        /// <returns>L/R 作業バッファとヘッダー用 OFDM 生成器。</returns>
        (Complex[] Left, Complex[] Right, OfdmGenerator Ofdm) CreateWorker() =>
            (new Complex[dataNeedLen], stereo ? new Complex[dataNeedLen] : Array.Empty<Complex>(), CreateHeaderOfdm());

        /// <summary>
        /// 指定ワウパラメータで先頭区間を補正し、作業バッファへ書き込みます。
        /// </summary>
        /// <param name="destLeft">補正結果の L バッファ。</param>
        /// <param name="destRight">補正結果の R バッファ（モノラル時は未使用可）。</param>
        /// <param name="ofdm">補正に使う OFDM 生成器。</param>
        /// <param name="needLen">補正するサンプル数。</param>
        /// <param name="amount">ワウ量。</param>
        /// <param name="wowPhase">wow 位相（ラジアン）。</param>
        /// <param name="flutterPhase">flutter 位相（ラジアン）。</param>
        void PrepareWork(
            Complex[] destLeft,
            Complex[] destRight,
            OfdmGenerator ofdm,
            int needLen,
            double amount,
            double wowPhase,
            double flutterPhase)
        {
            needLen = Math.Clamp(needLen, 1, dataNeedLen);
            ofdm.CorrectWowFlutterSegmentTo(
                leftSamples,
                0,
                needLen,
                destLeft.AsSpan(0, needLen),
                amount,
                wowPhase,
                flutterPhase);
            if (needLen < destLeft.Length)
            {
                Array.Clear(destLeft, needLen, destLeft.Length - needLen);
            }

            if (stereo)
            {
                ofdm.CorrectWowFlutterSegmentTo(
                    rightSamples,
                    0,
                    needLen,
                    destRight.AsSpan(0, needLen),
                    amount,
                    wowPhase,
                    flutterPhase);
                if (needLen < destRight.Length)
                {
                    Array.Clear(destRight, needLen, destRight.Length - needLen);
                }
            }
        }

        /// <summary>
        /// 指定位置でヘッダーパケット復号を試し、成功時にペイロードを返します。
        /// </summary>
        /// <param name="left">L チャネル PCM。</param>
        /// <param name="right">R チャネル PCM。</param>
        /// <param name="ofdm">ヘッダー用 OFDM 生成器。</param>
        /// <param name="start">復号開始サンプル位置。</param>
        /// <param name="payloadLength">ヘッダーペイロード長（バイト）。</param>
        /// <param name="rsLen">RS 符号化後バイト長。</param>
        /// <param name="bits">畳み込み後の総ビット数。</param>
        /// <param name="samples">想定 OFDM サンプル数。</param>
        /// <param name="pilot">期待パイロット先頭パターン。</param>
        /// <param name="endCursor">成功時のパケット終端カーソル。</param>
        /// <param name="meanAbsLlr">ソフト LLR の平均絶対値。</param>
        /// <param name="payload">復号したヘッダーペイロード。</param>
        /// <returns>パイロット一致かつ復号成功時 true。</returns>
        bool TryHeader(
            Complex[] left,
            Complex[] right,
            OfdmGenerator ofdm,
            int start,
            int payloadLength,
            int rsLen,
            int bits,
            int samples,
            byte[] pilot,
            out int endCursor,
            out double meanAbsLlr,
            out byte[] payload)
        {
            endCursor = start;
            meanAbsLlr = 0.0;
            payload = Array.Empty<byte>();
            if (!TryDecodeHeaderAt(
                    left,
                    right,
                    start,
                    logicalOffset: start,
                    ofdm,
                    bits,
                    bits,
                    samples,
                    payloadLength,
                    rsLen,
                    pilot,
                    stereoSplit: false,
                    perSymbolSearchRadius: searchRadius,
                    out payload,
                    out endCursor,
                    out meanAbsLlr))
            {
                return false;
            }

            try
            {
                EnsureHeaderCrc(payload, payloadLength == FileHeaderBytes ? "file header" : "block header");
                return true;
            }
            catch (InvalidDataException)
            {
                return false;
            }
        }

        /// <summary>
        /// 指定ワウで先頭区間を補正し、ファイルヘッダー復号の平均絶対 LLR をスコアとして評価します。
        /// </summary>
        /// <param name="destLeft">補正結果の L バッファ。</param>
        /// <param name="destRight">補正結果の R バッファ（モノラル時は未使用可）。</param>
        /// <param name="ofdm">補正に使う OFDM 生成器。</param>
        /// <param name="amount">ワウ量。</param>
        /// <param name="wowPhase">wow 位相（ラジアン）。</param>
        /// <param name="flutterPhase">flutter 位相（ラジアン）。</param>
        /// <returns>ファイルヘッダー復号成功時はワウ量・位相とスコア。失敗時は null。</returns>
        (double Amount, double WowPhase, double FlutterPhase, double Score)? EvalPrefix(
            Complex[] destLeft,
            Complex[] destRight,
            OfdmGenerator ofdm,
            double amount,
            double wowPhase,
            double flutterPhase)
        {
            PrepareWork(destLeft, destRight, ofdm, prefixLen, amount, wowPhase, flutterPhase);
            if (!TryHeader(
                    destLeft,
                    destRight,
                    ofdm,
                    expectedFhStart,
                    FileHeaderBytes,
                    rsByteLength,
                    bitCount,
                    sampleCount,
                    FileHeaderPilot,
                    out _,
                    out var llr,
                    out _))
            {
                return null;
            }

            return (amount, wowPhase, flutterPhase, llr);
        }

        /// <summary>
        /// 指定ワウで冒頭を補正し、ファイルヘッダー・ブロックヘッダー（任意でデータ部）の復号スコアを評価します。
        /// </summary>
        /// <param name="destLeft">補正結果の L バッファ。</param>
        /// <param name="destRight">補正結果の R バッファ（モノラル時は未使用可）。</param>
        /// <param name="ofdm">補正に使う OFDM 生成器。</param>
        /// <param name="amount">ワウ量。</param>
        /// <param name="wowPhase">wow 位相（ラジアン）。</param>
        /// <param name="flutterPhase">flutter 位相（ラジアン）。</param>
        /// <param name="tryDataBlock">データブロックの復号まで試す場合 true。</param>
        /// <returns>ファイルヘッダー復号成功時はワウ量・位相とスコア。失敗時は null。</returns>
        (double Amount, double WowPhase, double FlutterPhase, double Score)? EvalOpening(
            Complex[] destLeft,
            Complex[] destRight,
            OfdmGenerator ofdm,
            double amount,
            double wowPhase,
            double flutterPhase,
            bool tryDataBlock)
        {
            var need = tryDataBlock ? dataNeedLen : headerNeedLen;
            PrepareWork(destLeft, destRight, ofdm, need, amount, wowPhase, flutterPhase);

            if (!TryHeader(
                    destLeft,
                    destRight,
                    ofdm,
                    expectedFhStart,
                    FileHeaderBytes,
                    rsByteLength,
                    bitCount,
                    sampleCount,
                    FileHeaderPilot,
                    out var fhEnd,
                    out var fhLlr,
                    out _))
            {
                return null;
            }

            var score = fhLlr;
            var bhStart = fhEnd + _profile.BlockHeaderUnmodulatedSamples;
            if (bhStart + bhSampleCount > need
                || !TryHeader(
                    destLeft,
                    destRight,
                    ofdm,
                    bhStart,
                    BlockHeaderBytes,
                    bhRsByteLength,
                    bhBitCount,
                    bhSampleCount,
                    BlockHeaderPilot,
                    out var bhEnd,
                    out var bhLlr,
                    out var bhPayload))
            {
                return (amount, wowPhase, flutterPhase, score);
            }

            score += 1000.0 + bhLlr;
            if (!tryDataBlock)
            {
                return (amount, wowPhase, flutterPhase, score);
            }

            try
            {
                var blockSize = BinaryPrimitives.ReadInt32BigEndian(bhPayload.AsSpan(BlockHeaderSizeOffset, 4));
                if (blockSize < 0 || blockSize > DataBlockBytes)
                {
                    return (amount, wowPhase, flutterPhase, score);
                }

                var expectedHash = bhPayload.AsSpan(BlockHeaderBlockHashOffset, 32).ToArray();
                var (blockSc, blockModulation) = ReadBlockDataModulation(bhPayload);
                var blockDataOfdm = CreateDataOfdm(blockSc, blockModulation);
                var blockDataPunctureRate = ResolveDataPunctureRate(blockModulation);
                var bdSamples = DataPacketSamples(
                    blockDataOfdm,
                    Math.Max(1, blockSize),
                    _profile.ChannelMode,
                    blockModulation);
                var bdNeed = Math.Min(
                    dataNeedLen,
                    bhEnd
                    + bdSamples
                    + Math.Max(blockDataOfdm.SamplesPerOfdmSymbol * 8, _profile.SampleRate / 50));
                if (bdNeed > need)
                {
                    PrepareWork(destLeft, destRight, ofdm, bdNeed, amount, wowPhase, flutterPhase);
                    if (!TryHeader(
                            destLeft,
                            destRight,
                            ofdm,
                            expectedFhStart,
                            FileHeaderBytes,
                            rsByteLength,
                            bitCount,
                            sampleCount,
                            FileHeaderPilot,
                            out fhEnd,
                            out _,
                            out _)
                        || !TryHeader(
                            destLeft,
                            destRight,
                            ofdm,
                            fhEnd + _profile.BlockHeaderUnmodulatedSamples,
                            BlockHeaderBytes,
                            bhRsByteLength,
                            bhBitCount,
                            bhSampleCount,
                            BlockHeaderPilot,
                            out bhEnd,
                            out _,
                            out bhPayload))
                    {
                        return (amount, wowPhase, flutterPhase, score);
                    }
                }

                var dataCursor = bhEnd;
                var dataLogical = (long)bhEnd;
                var tuningLocal = new DecodeRuntimeTuning(
                    TurboIterationsMin: 4,
                    TurboIterationsMax: 6,
                    DataSyncMaxFullAttemptsWhenWowLocked: 2,
                    DataSyncMaxSoftOnlyAttemptsWhenWowLocked: 1,
                    SoftLlrAbortMeanAbsWhenWowLocked: 0.7);
                var padded = DecodeDataBlockSynced(
                    destLeft,
                    destRight,
                    ref dataCursor,
                    ref dataLogical,
                    blockDataOfdm,
                    Math.Max(blockDataOfdm.SamplesPerOfdmSymbol * 2, _profile.SampleRate / 200),
                    expectedBlockHash: expectedHash,
                    payloadLength: blockSize,
                    modulationScheme: blockModulation,
                    tuning: tuningLocal,
                    punctureRate: blockDataPunctureRate,
                    wowLocked: true,
                    statusBoard: null,
                    out _,
                    onSoftProgress: null);
                if (padded.Length > 0)
                {
                    score += 1_000_000.0;

                    try
                    {
                        var bh1Start = dataCursor + _profile.BlockHeaderUnmodulatedSamples;
                        var need2 = Math.Min(
                            dataNeedLen,
                            bh1Start
                            + bhSampleCount
                            + bdSamples
                            + Math.Max(blockDataOfdm.SamplesPerOfdmSymbol * 8, _profile.SampleRate / 50));
                        if (need2 > need)
                        {
                            PrepareWork(destLeft, destRight, ofdm, need2, amount, wowPhase, flutterPhase);
                            if (!TryHeader(
                                    destLeft,
                                    destRight,
                                    ofdm,
                                    expectedFhStart,
                                    FileHeaderBytes,
                                    rsByteLength,
                                    bitCount,
                                    sampleCount,
                                    FileHeaderPilot,
                                    out fhEnd,
                                    out _,
                                    out _)
                                || !TryHeader(
                                    destLeft,
                                    destRight,
                                    ofdm,
                                    fhEnd + _profile.BlockHeaderUnmodulatedSamples,
                                    BlockHeaderBytes,
                                    bhRsByteLength,
                                    bhBitCount,
                                    bhSampleCount,
                                    BlockHeaderPilot,
                                    out bhEnd,
                                    out _,
                                    out bhPayload))
                            {
                                return (amount, wowPhase, flutterPhase, score);
                            }

                            dataCursor = bhEnd;
                            dataLogical = bhEnd;
                            padded = DecodeDataBlockSynced(
                                destLeft,
                                destRight,
                                ref dataCursor,
                                ref dataLogical,
                                blockDataOfdm,
                                Math.Max(blockDataOfdm.SamplesPerOfdmSymbol * 2, _profile.SampleRate / 200),
                                expectedBlockHash: expectedHash,
                                payloadLength: blockSize,
                                modulationScheme: blockModulation,
                                tuning: tuningLocal,
                                punctureRate: blockDataPunctureRate,
                                wowLocked: true,
                                statusBoard: null,
                                out _,
                                onSoftProgress: null);
                            if (padded.Length == 0)
                            {
                                return (amount, wowPhase, flutterPhase, score);
                            }

                            bh1Start = dataCursor + _profile.BlockHeaderUnmodulatedSamples;
                        }

                        if (bh1Start + bhSampleCount <= destLeft.Length
                            && TryHeader(
                                destLeft,
                                destRight,
                                ofdm,
                                bh1Start,
                                BlockHeaderBytes,
                                bhRsByteLength,
                                bhBitCount,
                                bhSampleCount,
                                BlockHeaderPilot,
                                out var bh1End,
                                out var bh1Llr,
                                out var bh1Payload))
                        {
                            score += 1000.0 + bh1Llr;
                            var blockSize1 = BinaryPrimitives.ReadInt32BigEndian(bh1Payload.AsSpan(BlockHeaderSizeOffset, 4));
                            if (blockSize1 >= 0 && blockSize1 <= DataBlockBytes)
                            {
                                var expectedHash1 = bh1Payload.AsSpan(BlockHeaderBlockHashOffset, 32).ToArray();
                                var (blockSc1, blockMod1) = ReadBlockDataModulation(bh1Payload);
                                var ofdm1 = CreateDataOfdm(blockSc1, blockMod1);
                                var puncture1 = ResolveDataPunctureRate(blockMod1);
                                var c1 = bh1End;
                                var l1 = (long)bh1End;
                                var padded1 = DecodeDataBlockSynced(
                                    destLeft,
                                    destRight,
                                    ref c1,
                                    ref l1,
                                    ofdm1,
                                    Math.Max(ofdm1.SamplesPerOfdmSymbol * 2, _profile.SampleRate / 200),
                                    expectedBlockHash: expectedHash1,
                                    payloadLength: blockSize1,
                                    modulationScheme: blockMod1,
                                    tuning: tuningLocal,
                                    punctureRate: puncture1,
                                    wowLocked: true,
                                    statusBoard: null,
                                    out _,
                                    onSoftProgress: null);
                                if (padded1.Length > 0)
                                {
                                    score += 1_000_000.0;
                                }
                            }
                        }
                    }
                    catch
                    {
                    }
                }
            }
            catch
            {
            }

            return (amount, wowPhase, flutterPhase, score);
        }

        var amounts = new[] { WowFlutterWarp.MaxCorrectableAmount, 0.003 };
        const int phaseSteps = 18;
        var coarseTotal = amounts.Length * phaseSteps * phaseSteps;
        var done = 0;
        var parallelOpts = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount)
        };

        /// <summary>
        /// 粗探索の完了数を増やし、間引きして onProgress へ通知します。
        /// </summary>
        void ReportProgress()
        {
            var d = Interlocked.Increment(ref done);
            if ((d & 3) == 0 || d >= coarseTotal + 250)
            {
                onProgress?.Invoke(Math.Min(d, coarseTotal + 250), coarseTotal + 250);
            }
        }

        var prefixHits = new ConcurrentBag<(double Amount, double WowPhase, double FlutterPhase, double Score)>();
        foreach (var amount in amounts)
        {
            using var cts = new CancellationTokenSource();
            var opts = new ParallelOptions
            {
                MaxDegreeOfParallelism = parallelOpts.MaxDegreeOfParallelism,
                CancellationToken = cts.Token
            };
            var foundBefore = prefixHits.Count;
            try
            {
                Parallel.For(
                    0,
                    phaseSteps * phaseSteps,
                    opts,
                    CreateWorker,
                    (flat, state, worker) =>
                    {
                        if (state.ShouldExitCurrentIteration)
                        {
                            return worker;
                        }

                        ReportProgress();
                        var wi = flat / phaseSteps;
                        var fi = flat % phaseSteps;
                        var wowPhase = wi * (2.0 * Math.PI / phaseSteps);
                        var flutterPhase = fi * (2.0 * Math.PI / phaseSteps);
                        var hit = EvalPrefix(worker.Left, worker.Right, worker.Ofdm, amount, wowPhase, flutterPhase);
                        if (hit is { } h)
                        {
                            prefixHits.Add(h);
                            if (prefixHits.Count >= 24)
                            {
                                cts.Cancel();
                                state.Stop();
                            }
                        }

                        return worker;
                    },
                    _ => { });
            }
            catch (OperationCanceledException)
            {
            }
            catch (AggregateException ae) when (ae.InnerExceptions.All(static e => e is OperationCanceledException))
            {
            }

            var foundForAmount = prefixHits.Count - foundBefore;
            if (prefixHits.Count >= 24)
            {
                break;
            }

            if (amount == WowFlutterWarp.MaxCorrectableAmount && foundForAmount >= 3)
            {
                break;
            }
        }

        if (prefixHits.Count == 0)
        {
            return null;
        }

        var prefixHitList = prefixHits.ToList();
        prefixHitList.Sort((a, b) => b.Score.CompareTo(a.Score));
        var centers = new List<(double Amount, double WowPhase, double FlutterPhase, double Score)>();
        foreach (var hit in prefixHitList)
        {
            var near = false;
            foreach (var c in centers)
            {
                if (Math.Abs(WrapPhase(hit.WowPhase - c.WowPhase)) < 0.35
                    && Math.Abs(WrapPhase(hit.FlutterPhase - c.FlutterPhase)) < 0.35
                    && Math.Abs(hit.Amount - c.Amount) < 1e-9)
                {
                    near = true;
                    break;
                }
            }

            if (!near)
            {
                centers.Add(hit);
            }

            if (centers.Count >= 4)
            {
                break;
            }
        }

        (double Amount, double WowPhase, double FlutterPhase, double Score)? bestBh = null;
        foreach (var center in centers)
        {
            var amountA = WowFlutterWarp.MaxCorrectableAmount;
            if (TryEvaluateBhAmount(amountA, center, ref bestBh))
            {
                break;
            }

            var amountB = center.Amount;
            if (amountB != amountA && TryEvaluateBhAmount(amountB, center, ref bestBh))
            {
                break;
            }

            const double amountC = 0.003;
            if (amountC != amountA && amountC != amountB && TryEvaluateBhAmount(amountC, center, ref bestBh))
            {
                break;
            }

            if (bestBh is { } locked && locked.Score >= 1000.0)
            {
                break;
            }
        }

        /// <summary>
        /// 指定ワウ量で位相近傍を並列評価し、BH ロック候補を best に反映します。
        /// </summary>
        /// <param name="amount">評価するワウ量。</param>
        /// <param name="center">粗探索で得た位相・スコア中心。</param>
        /// <param name="best">これまでに得た最良 BH ロック候補。</param>
        /// <returns>十分なスコアのロックが得られた場合 true。</returns>
        bool TryEvaluateBhAmount(
            double amount,
            (double Amount, double WowPhase, double FlutterPhase, double Score) center,
            ref (double Amount, double WowPhase, double FlutterPhase, double Score)? best)
        {
            var bag = new ConcurrentBag<(double Amount, double WowPhase, double FlutterPhase, double Score)>();
            Parallel.For(
                -20,
                21,
                parallelOpts,
                CreateWorker,
                (k, _, worker) =>
                {
                    ReportProgress();
                    var hit = EvalOpening(
                        worker.Left,
                        worker.Right,
                        worker.Ofdm,
                        amount,
                        center.WowPhase + (k * 0.02),
                        center.FlutterPhase,
                        tryDataBlock: false);
                    if (hit is { } h)
                    {
                        bag.Add(h);
                    }

                    return worker;
                },
                _ => { });

            foreach (var hit in bag)
            {
                if (best is null || hit.Score > best.Value.Score)
                {
                    best = hit;
                }
            }

            return best is { } b0 && b0.Score >= 1000.0 && Math.Abs(b0.Amount - amount) < 1e-9;
        }

        if (bestBh is null)
        {
            return null;
        }

        var best = bestBh.Value;
        {
            var flutterBag = new ConcurrentBag<(double Amount, double WowPhase, double FlutterPhase, double Score)>();
            Parallel.For(
                -12,
                13,
                parallelOpts,
                CreateWorker,
                (k, _, worker) =>
                {
                    ReportProgress();
                    var hit = EvalOpening(
                        worker.Left,
                        worker.Right,
                        worker.Ofdm,
                        best.Amount,
                        best.WowPhase,
                        best.FlutterPhase + (k * 0.02),
                        tryDataBlock: false);
                    if (hit is { } h)
                    {
                        flutterBag.Add(h);
                    }

                    return worker;
                },
                _ => { });
            foreach (var hit in flutterBag)
            {
                if (hit.Score > best.Score)
                {
                    best = hit;
                }
            }
        }

        /// <summary>
        /// 0 を中心に ±1, ±2, … と広がる探索オフセット列を生成します。
        /// </summary>
        /// <param name="maxAbs">オフセット絶対値の上限。</param>
        /// <returns>0, +1, −1, +2, −2, … の順の整数列。</returns>
        static IEnumerable<int> SpiralOffsets(int maxAbs)
        {
            yield return 0;
            for (var d = 1; d <= maxAbs; d++)
            {
                yield return d;
                yield return -d;
            }
        }

        (double Amount, double WowPhase, double FlutterPhase, double Score)? bestWithData = null;
        var spiralWow = SpiralOffsets(20).ToArray();
        const int spiralChunk = 8;
        for (var chunkStart = 0; chunkStart < spiralWow.Length; chunkStart += spiralChunk)
        {
            var chunkEnd = Math.Min(spiralWow.Length, chunkStart + spiralChunk);
            var bag = new ConcurrentBag<(double Amount, double WowPhase, double FlutterPhase, double Score)>();
            Parallel.For(
                chunkStart,
                chunkEnd,
                parallelOpts,
                CreateWorker,
                (idx, _, worker) =>
                {
                    ReportProgress();
                    var k = spiralWow[idx];
                    var hit = EvalOpening(
                        worker.Left,
                        worker.Right,
                        worker.Ofdm,
                        best.Amount,
                        best.WowPhase + (k * 0.002),
                        best.FlutterPhase,
                        tryDataBlock: true);
                    if (hit is { } h)
                    {
                        bag.Add(h);
                    }

                    return worker;
                },
                _ => { });

            foreach (var hit in bag)
            {
                if (bestWithData is null || hit.Score > bestWithData.Value.Score)
                {
                    bestWithData = hit;
                }
            }

            if (bestWithData is { } early && early.Score >= 1_000_000.0)
            {
                var refined = early;
                foreach (var dw in SpiralOffsets(12))
                {
                    ReportProgress();
                    var wHit = EvalOpening(
                        workLeft,
                        workRight,
                        headerOfdm,
                        refined.Amount,
                        refined.WowPhase + (dw * 0.001),
                        refined.FlutterPhase,
                        tryDataBlock: true);
                    if (wHit is { } wh && wh.Score > refined.Score)
                    {
                        refined = wh;
                    }
                }

                foreach (var df in SpiralOffsets(40))
                {
                    ReportProgress();
                    var fHit = EvalOpening(
                        workLeft,
                        workRight,
                        headerOfdm,
                        refined.Amount,
                        refined.WowPhase,
                        refined.FlutterPhase + (df * 0.004),
                        tryDataBlock: true);
                    if (fHit is { } fh && fh.Score > refined.Score)
                    {
                        refined = fh;
                    }
                }

                foreach (var dw in SpiralOffsets(8))
                {
                    ReportProgress();
                    var wHit = EvalOpening(
                        workLeft,
                        workRight,
                        headerOfdm,
                        refined.Amount,
                        refined.WowPhase + (dw * 0.001),
                        refined.FlutterPhase,
                        tryDataBlock: true);
                    if (wHit is { } wh && wh.Score > refined.Score)
                    {
                        refined = wh;
                    }
                }

                return (refined.Amount, refined.WowPhase, refined.FlutterPhase);
            }
        }

        if (bestWithData is null || bestWithData.Value.Score < 1_000_000.0)
        {
            var spiralFlutter = SpiralOffsets(15).ToArray();
            for (var chunkStart = 0; chunkStart < spiralFlutter.Length; chunkStart += spiralChunk)
            {
                var chunkEnd = Math.Min(spiralFlutter.Length, chunkStart + spiralChunk);
                var bag = new ConcurrentBag<(double Amount, double WowPhase, double FlutterPhase, double Score)>();
                Parallel.For(
                    chunkStart,
                    chunkEnd,
                    parallelOpts,
                    CreateWorker,
                    (idx, _, worker) =>
                    {
                        ReportProgress();
                        var k = spiralFlutter[idx];
                        var hit = EvalOpening(
                            worker.Left,
                            worker.Right,
                            worker.Ofdm,
                            best.Amount,
                            best.WowPhase,
                            best.FlutterPhase + (k * 0.002),
                            tryDataBlock: true);
                        if (hit is { } h)
                        {
                            bag.Add(h);
                        }

                        return worker;
                    },
                    _ => { });

                foreach (var hit in bag)
                {
                    if (bestWithData is null || hit.Score > bestWithData.Value.Score)
                    {
                        bestWithData = hit;
                    }
                }

                if (bestWithData is { } ok && ok.Score >= 1_000_000.0)
                {
                    return (ok.Amount, ok.WowPhase, ok.FlutterPhase);
                }
            }
        }

        if (bestWithData is { } bdFinal && bdFinal.Score >= 1_000_000.0)
        {
            return (bdFinal.Amount, bdFinal.WowPhase, bdFinal.FlutterPhase);
        }

        return null;

        /// <summary>
        /// 位相角を −π〜π の主値へ折り返します。
        /// </summary>
        /// <param name="x">折り返す前の位相（ラジアン）。</param>
        /// <returns>−π〜π に正規化した位相。</returns>
        static double WrapPhase(double x)
        {
            while (x > Math.PI)
            {
                x -= 2.0 * Math.PI;
            }

            while (x < -Math.PI)
            {
                x += 2.0 * Math.PI;
            }

            return x;
        }
    }

    /// <summary>
    /// 指定サンプル数の無音を PCM バッファへ追加します。
    /// </summary>
    /// <param name="leftPcm">左チャネル出力バッファ。</param>
    /// <param name="rightPcm">右チャネル出力バッファ。</param>
    /// <param name="sampleCount">追加する無音サンプル数。</param>
    /// <param name="stereo">true のとき右チャネルにも無音を追加する。</param>
    private static void AppendSilence(List<Complex> leftPcm, List<Complex> rightPcm, int sampleCount, bool stereo)
    {
        for (var i = 0; i < sampleCount; i++)
        {
            leftPcm.Add(Complex.Zero);
            if (stereo)
            {
                rightPcm.Add(Complex.Zero);
            }
        }
    }

    /// <summary>
    /// 左右チャンネルのサンプル対を PCM バッファへ追加します。
    /// </summary>
    /// <param name="leftPcm">左チャネル出力バッファ。</param>
    /// <param name="rightPcm">右チャネル出力バッファ。</param>
    /// <param name="pair">追加する L/R サンプル配列の組。</param>
    private static void AppendPair(List<Complex> leftPcm, List<Complex> rightPcm, (Complex[] Left, Complex[] Right) pair)
    {
        leftPcm.AddRange(pair.Left);
        if (pair.Right.Length == 0)
        {
            return;
        }

        rightPcm.AddRange(pair.Right);
    }

    /// <summary>
    /// 指定サンプル数だけカーソルを進めます。
    /// </summary>
    /// <param name="samples">入力サンプル列（長さ検査に使用）。</param>
    /// <param name="cursor">現在の読み取り位置。</param>
    /// <param name="count">スキップするサンプル数。</param>
    /// <returns>スキップ後の新しいカーソル位置。</returns>
    private static int SkipSamples(Complex[] samples, int cursor, int count)
    {
        var next = cursor + count;
        if (next > samples.Length)
        {
            throw new InvalidDataException("WAV ended while skipping preamble/silence.");
        }

        return next;
    }

    /// <summary>
    /// カーソル位置から指定サンプル数を切り出して返します。
    /// </summary>
    /// <param name="samples">入力サンプル列。</param>
    /// <param name="cursor">読み取り位置（切り出し後に更新）。</param>
    /// <param name="count">切り出すサンプル数。</param>
    /// <returns>切り出したサンプル配列のコピー。</returns>
    private static Complex[] TakeSamples(Complex[] samples, ref int cursor, int count)
    {
        if (cursor + count > samples.Length)
        {
            throw new InvalidDataException("WAV ended while reading OFDM payload.");
        }

        var slice = new Complex[count];
        Array.Copy(samples, cursor, slice, 0, count);
        cursor += count;
        return slice;
    }

    /// <summary>
    /// 送信時に分割したデータブロック 1 件分のペイロードです。
    /// </summary>
    /// <param name="Payload">ブロック本体のバイト列（最大 16384 バイト）。</param>
    /// <param name="PayloadLength">有効ペイロード長（バイト）。</param>
    private readonly record struct DataBlock(byte[] Payload, int PayloadLength);
}

/// <summary>
/// Complex サンプル列を PCM16 WAV として書き出すユーティリティです。
/// </summary>
public static class WavWriter
{
    /// <summary>
    /// ストリーミング書き込み用の WAV ライターを作成します。
    /// </summary>
    /// <param name="path">出力 WAV ファイルパス。</param>
    /// <param name="sampleRate">サンプリング周波数（Hz）。</param>
    /// <param name="peakTarget">正規化後のピーク振幅目標（0〜1）。</param>
    /// <param name="channelMode">モノラル／ステレオの出力構成。</param>
    /// <returns>チャンク追記可能なストリーミング WAV ライター。</returns>
    public static StreamingPcm16Writer CreateStreamingPcm16(
        string path,
        int sampleRate,
        double peakTarget,
        ChannelMode channelMode)
    {
        return new StreamingPcm16Writer(path, sampleRate, peakTarget, channelMode);
    }

    /// <summary>
    /// 指定チャンネルモードで PCM16 WAV を書き出します。
    /// </summary>
    /// <param name="path">出力 WAV ファイルパス。</param>
    /// <param name="sampleRate">サンプリング周波数（Hz）。</param>
    /// <param name="left">左チャネルの Complex サンプル列。</param>
    /// <param name="right">右チャネルの Complex サンプル列。</param>
    /// <param name="peakTarget">正規化後のピーク振幅目標（0〜1）。</param>
    /// <param name="channelMode">モノラル／ステレオの出力構成。</param>
    public static void WritePcm16(
        string path,
        int sampleRate,
        Complex[] left,
        Complex[] right,
        double peakTarget,
        ChannelMode channelMode)
    {
        if (channelMode == ChannelMode.Mono)
        {
            WriteMono16(path, sampleRate, left, peakTarget);
            return;
        }

        WriteStereo16(path, sampleRate, left, right, peakTarget);
    }

    /// <summary>
    /// モノラルの Complex サンプル列を PCM16 WAV として書き出します。
    /// </summary>
    /// <param name="path">出力 WAV ファイルパス。</param>
    /// <param name="sampleRate">サンプリング周波数（Hz）。</param>
    /// <param name="samples">書き出すモノラル Complex サンプル列。</param>
    /// <param name="peakTarget">正規化後のピーク振幅目標（0〜1）。</param>
    public static void WriteMono16(
        string path,
        int sampleRate,
        Complex[] samples,
        double peakTarget)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(samples);

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);

        var peak = SimdMath.MaxAbsReals(samples);

        var scale = peak > 0.0 ? peakTarget / peak : 1.0;
        var dataBytes = samples.Length * sizeof(short);

        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var writer = new BinaryWriter(stream);

        writer.Write(Encoding.ASCII.GetBytes("RIFF"));
        writer.Write(36 + dataBytes);
        writer.Write(Encoding.ASCII.GetBytes("WAVE"));

        writer.Write(Encoding.ASCII.GetBytes("fmt "));
        writer.Write(16);
        writer.Write((short)1); // PCM
        writer.Write((short)1); // mono
        writer.Write(sampleRate);
        writer.Write(sampleRate * sizeof(short));
        writer.Write((short)sizeof(short));
        writer.Write((short)16);

        writer.Write(Encoding.ASCII.GetBytes("data"));
        writer.Write(dataBytes);
        for (var i = 0; i < samples.Length; i++)
        {
            writer.Write(ToPcm16(samples[i].Real, scale));
        }
    }

    /// <summary>
    /// ステレオの Complex サンプル列を PCM16 WAV として書き出します。
    /// </summary>
    /// <param name="path">出力 WAV ファイルパス。</param>
    /// <param name="sampleRate">サンプリング周波数（Hz）。</param>
    /// <param name="left">左チャネルの Complex サンプル列。</param>
    /// <param name="right">右チャネルの Complex サンプル列。</param>
    /// <param name="peakTarget">正規化後のピーク振幅目標（0〜1）。</param>
    public static void WriteStereo16(
        string path,
        int sampleRate,
        Complex[] left,
        Complex[] right,
        double peakTarget)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        if (left.Length != right.Length)
        {
            throw new ArgumentException("Left/Right sample lengths must match.");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);

        var peak = Math.Max(SimdMath.MaxAbsReals(left), SimdMath.MaxAbsReals(right));

        var scale = peak > 0.0 ? peakTarget / peak : 1.0;
        var dataBytes = left.Length * sizeof(short) * 2;

        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var writer = new BinaryWriter(stream);

        writer.Write(Encoding.ASCII.GetBytes("RIFF"));
        writer.Write(36 + dataBytes);
        writer.Write(Encoding.ASCII.GetBytes("WAVE"));

        writer.Write(Encoding.ASCII.GetBytes("fmt "));
        writer.Write(16);
        writer.Write((short)1); // PCM
        writer.Write((short)2); // stereo L/R
        writer.Write(sampleRate);
        writer.Write(sampleRate * sizeof(short) * 2);
        writer.Write((short)(sizeof(short) * 2));
        writer.Write((short)16);

        writer.Write(Encoding.ASCII.GetBytes("data"));
        writer.Write(dataBytes);
        for (var i = 0; i < left.Length; i++)
        {
            writer.Write(ToPcm16(left[i].Real, scale));
            writer.Write(ToPcm16(right[i].Real, scale));
        }
    }

    /// <summary>
    /// 正規化済み振幅値を PCM16 値へ変換します。
    /// </summary>
    /// <param name="value">変換する実数値振幅（−1〜1 想定）。</param>
    /// <param name="scale">ピーク正規化用の倍率。</param>
    /// <returns>16 ビット PCM サンプル値。</returns>
    private static short ToPcm16(double value, double scale)
    {
        return (short)Math.Round(Math.Clamp(value * scale, -1.0, 1.0) * short.MaxValue);
    }

    /// <summary>
    /// PCM16 WAV を逐次書き込むストリーミングライターです。
    /// </summary>
    public sealed class StreamingPcm16Writer : IDisposable
    {

        private readonly FileStream _stream;

        private readonly BinaryWriter _writer;

        private readonly ChannelMode _channelMode;

        private readonly int _sampleRate;

        private readonly double _scale;

        private long _sampleFrames;

        private bool _disposed;

        /// <summary>
        /// 指定パスへストリーミング WAV ライターを開きます。
        /// </summary>
        /// <param name="path">出力 WAV ファイルパス。</param>
        /// <param name="sampleRate">サンプリング周波数（Hz）。</param>
        /// <param name="peakTarget">ピーク正規化目標（0〜1）。</param>
        /// <param name="channelMode">モノラル／ステレオ。</param>
        internal StreamingPcm16Writer(string path, int sampleRate, double peakTarget, ChannelMode channelMode)
        {
            ArgumentNullException.ThrowIfNull(path);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);

            _channelMode = channelMode;
            _sampleRate = sampleRate;
            _scale = Math.Clamp(peakTarget, 0.0, 1.0);
            _stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
            _writer = new BinaryWriter(_stream, Encoding.ASCII, leaveOpen: true);
            WriteHeaderPlaceholder();
        }

        /// <summary>
        /// PCM チャンクを追記します。
        /// </summary>
        /// <param name="left">左チャネルの Complex サンプル列。</param>
        /// <param name="right">右チャネルの Complex サンプル列（モノラル時は無視）。</param>
        public void WriteChunk(ReadOnlySpan<Complex> left, ReadOnlySpan<Complex> right)
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(StreamingPcm16Writer));
            }

            if (_channelMode == ChannelMode.Mono)
            {
                for (var i = 0; i < left.Length; i++)
                {
                    _writer.Write(ToPcm16(left[i].Real, _scale));
                }

                _sampleFrames += left.Length;
                return;
            }

            if (left.Length != right.Length)
            {
                throw new ArgumentException("Left/Right sample lengths must match for stereo.");
            }

            for (var i = 0; i < left.Length; i++)
            {
                _writer.Write(ToPcm16(left[i].Real, _scale));
                _writer.Write(ToPcm16(right[i].Real, _scale));
            }

            _sampleFrames += left.Length;
        }

        /// <summary>
        /// WAV ヘッダーサイズを確定してストリームを破棄します。
        /// </summary>
        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            var channels = _channelMode == ChannelMode.Mono ? 1 : 2;
            var dataBytesLong = _sampleFrames * sizeof(short) * channels;
            if (dataBytesLong > int.MaxValue)
            {
                throw new InvalidOperationException("WAV data exceeds RIFF 32-bit size limit.");
            }

            var dataBytes = (int)dataBytesLong;
            var riffSize = 36 + dataBytes;

            _writer.Flush();
            var end = _stream.Position;
            _stream.Seek(4, SeekOrigin.Begin);
            _writer.Write(riffSize);
            _stream.Seek(40, SeekOrigin.Begin);
            _writer.Write(dataBytes);
            _stream.Seek(end, SeekOrigin.Begin);

            _writer.Dispose();
            _stream.Dispose();
            _disposed = true;
        }

        /// <summary>
        /// サイズ未確定の WAV ヘッダーを書き込みます。
        /// </summary>
        private void WriteHeaderPlaceholder()
        {
            var channels = _channelMode == ChannelMode.Mono ? 1 : 2;
            var blockAlign = (short)(sizeof(short) * channels);
            var byteRate = _sampleRate * blockAlign;

            _writer.Write(Encoding.ASCII.GetBytes("RIFF"));
            _writer.Write(0); // Dispose 時に RIFF チャンクサイズを書き戻す
            _writer.Write(Encoding.ASCII.GetBytes("WAVE"));

            _writer.Write(Encoding.ASCII.GetBytes("fmt "));
            _writer.Write(16);
            _writer.Write((short)1); // PCM
            _writer.Write((short)channels);
            _writer.Write(_sampleRate);
            _writer.Write(byteRate);
            _writer.Write(blockAlign);
            _writer.Write((short)16);

            _writer.Write(Encoding.ASCII.GetBytes("data"));
            _writer.Write(0); // Dispose 時に data チャンクサイズを書き戻す
        }
    }
}

/// <summary>
/// PCM16 WAV を読み込み Complex サンプル列へ変換するユーティリティです。
/// </summary>
public static class WavReader
{
    /// <summary>
    /// WAV のチャンネル数（1ch/2ch）を取得します。
    /// </summary>
    /// <param name="path">対象 WAV ファイルパス。</param>
    /// <returns>チャンネル数（1 または 2）。</returns>
    public static int PeekChannelCount(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var reader = new BinaryReader(stream);

        var riff = Encoding.ASCII.GetString(reader.ReadBytes(4));
        if (riff != "RIFF")
        {
            throw new InvalidDataException("Not a RIFF file.");
        }

        reader.ReadInt32();
        var wave = Encoding.ASCII.GetString(reader.ReadBytes(4));
        if (wave != "WAVE")
        {
            throw new InvalidDataException("Not a WAVE file.");
        }

        while (stream.Position + 8 <= stream.Length)
        {
            var chunkId = Encoding.ASCII.GetString(reader.ReadBytes(4));
            var chunkSize = reader.ReadInt32();
            if (chunkId == "fmt ")
            {
                var format = reader.ReadInt16();
                var channels = reader.ReadInt16();
                if (format != 1 || channels is not (1 or 2))
                {
                    throw new NotSupportedException("Only PCM 1ch/2ch WAV is supported.");
                }

                return channels;
            }

            stream.Position += Math.Max(0, chunkSize);
            if ((chunkSize & 1) != 0)
            {
                stream.Position += 1;
            }
        }

        throw new InvalidDataException("fmt chunk not found.");
    }

    /// <summary>
    /// WAV のサンプリング周波数を取得します。
    /// </summary>
    /// <param name="path">対象 WAV ファイルパス。</param>
    /// <returns>サンプリング周波数（Hz）。</returns>
    public static int PeekSampleRate(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var reader = new BinaryReader(stream);

        var riff = Encoding.ASCII.GetString(reader.ReadBytes(4));
        if (riff != "RIFF")
        {
            throw new InvalidDataException("Not a RIFF file.");
        }

        reader.ReadInt32();
        var wave = Encoding.ASCII.GetString(reader.ReadBytes(4));
        if (wave != "WAVE")
        {
            throw new InvalidDataException("Not a WAVE file.");
        }

        while (stream.Position + 8 <= stream.Length)
        {
            var chunkId = Encoding.ASCII.GetString(reader.ReadBytes(4));
            var chunkSize = reader.ReadInt32();
            if (chunkId == "fmt ")
            {
                reader.ReadInt16();
                reader.ReadInt16();
                var sampleRate = reader.ReadInt32();
                if (sampleRate <= 0)
                {
                    throw new InvalidDataException("WAV sample rate is invalid.");
                }

                return sampleRate;
            }

            stream.Position += Math.Max(0, chunkSize);
            if ((chunkSize & 1) != 0)
            {
                stream.Position += 1;
            }
        }

        throw new InvalidDataException("fmt chunk not found.");
    }

    /// <summary>
    /// PCM16 WAV を Complex サンプル列として読み込みます。
    /// </summary>
    /// <param name="path">WAV ファイルパス。</param>
    /// <returns>L/R の PCM サンプル列。</returns>
    public static (Complex[] Left, Complex[] Right) ReadPcm16(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var reader = new BinaryReader(stream);

        var riff = Encoding.ASCII.GetString(reader.ReadBytes(4));
        if (riff != "RIFF")
        {
            throw new InvalidDataException("Not a RIFF file.");
        }

        reader.ReadInt32();
        var wave = Encoding.ASCII.GetString(reader.ReadBytes(4));
        if (wave != "WAVE")
        {
            throw new InvalidDataException("Not a WAVE file.");
        }

        short channels = 0;
        short bitsPerSample = 0;
        byte[]? data = null;

        while (stream.Position + 8 <= stream.Length)
        {
            var chunkId = Encoding.ASCII.GetString(reader.ReadBytes(4));
            var chunkSize = reader.ReadInt32();
            if (chunkId == "fmt ")
            {
                var format = reader.ReadInt16();
                channels = reader.ReadInt16();
                reader.ReadInt32();
                reader.ReadInt32();
                reader.ReadInt16();
                bitsPerSample = reader.ReadInt16();
                var remaining = chunkSize - 16;
                if (remaining > 0)
                {
                    reader.ReadBytes(remaining);
                }

                if (format != 1 || bitsPerSample != 16 || channels is not (1 or 2))
                {
                    throw new InvalidDataException("Expected 16-bit mono or stereo PCM WAV.");
                }
            }
            else if (chunkId == "data")
            {
                data = reader.ReadBytes(chunkSize);
                if ((chunkSize & 1) != 0 && stream.Position < stream.Length)
                {
                    reader.ReadByte();
                }
            }
            else
            {
                reader.ReadBytes(chunkSize);
                if ((chunkSize & 1) != 0 && stream.Position < stream.Length)
                {
                    reader.ReadByte();
                }
            }
        }

        if (data is null)
        {
            throw new InvalidDataException("WAV data chunk not found.");
        }

        if (channels == 1)
        {
            var sampleCount = data.Length / 2;
            var left = new Complex[sampleCount];
            for (var i = 0; i < sampleCount; i++)
            {
                var o = i * 2;
                var s = (short)(data[o] | (data[o + 1] << 8));
                left[i] = new Complex(s / (double)short.MaxValue, 0.0);
            }

            return (left, Array.Empty<Complex>());
        }

        var stereoCount = data.Length / 4;
        var leftCh = new Complex[stereoCount];
        var rightCh = new Complex[stereoCount];
        for (var i = 0; i < stereoCount; i++)
        {
            var o = i * 4;
            var l = (short)(data[o] | (data[o + 1] << 8));
            var r = (short)(data[o + 2] | (data[o + 3] << 8));
            leftCh[i] = new Complex(l / (double)short.MaxValue, 0.0);
            rightCh[i] = new Complex(r / (double)short.MaxValue, 0.0);
        }

        return (leftCh, rightCh);
    }

    /// <summary>
    /// ステレオ PCM16 WAV を読み込み、左右チャネルのサンプル列を返します。
    /// </summary>
    /// <param name="path">読み込むステレオ WAV ファイルパス。</param>
    /// <returns>左・右チャネルの Complex サンプル列。</returns>
    public static (Complex[] Left, Complex[] Right) ReadStereo16(string path)
    {
        var (left, right) = ReadPcm16(path);
        if (right.Length == 0)
        {
            throw new InvalidDataException("Expected 16-bit stereo (2ch) PCM WAV.");
        }

        return (left, right);
    }
}

/// <summary>
/// PCM16 WAV をチャンク単位で順次読み込むストリームリーダーです。
/// 全データを一括展開せずに処理できます。
/// </summary>
public sealed class WavPcmStreamReader : IDisposable
{

    private readonly FileStream _stream;

    private readonly BinaryReader _reader;

    private readonly short _channels;

    private readonly int _sampleRate;

    private readonly long _dataStart;

    private readonly long _dataLength;

    private long _dataPosition;

    private bool _disposed;

    /// <summary>
    /// 既存のストリームと data チャンク位置からリーダーを構築します。
    /// </summary>
    /// <param name="stream">入力ファイルストリーム。</param>
    /// <param name="reader">ストリーム上のバイナリリーダー。</param>
    /// <param name="channels">チャンネル数（1 または 2）。</param>
    /// <param name="sampleRate">サンプリング周波数（Hz）。</param>
    /// <param name="dataStart">data チャンク先頭のファイル位置。</param>
    /// <param name="dataLength">data チャンクのバイト長。</param>
    private WavPcmStreamReader(
        FileStream stream,
        BinaryReader reader,
        short channels,
        int sampleRate,
        long dataStart,
        long dataLength)
    {
        _stream = stream;
        _reader = reader;
        _channels = channels;
        _sampleRate = sampleRate;
        _dataStart = dataStart;
        _dataLength = dataLength;
        _dataPosition = 0;
        _stream.Position = dataStart;
    }

    /// <summary>チャンネル数（1 または 2）です。</summary>
    public int Channels => _channels;

    /// <summary>サンプルレートです。</summary>
    public int SampleRate => _sampleRate;

    /// <summary>総フレーム数です。</summary>
    public long TotalFrames => _dataLength / (_channels * 2);

    /// <summary>読み込み済みフレーム数です。</summary>
    public long FramesRead => _dataPosition / (_channels * 2);

    /// <summary>読み込み進捗（0.0〜1.0）です。</summary>
    public double Progress =>
        _dataLength <= 0 ? 1.0 : Math.Clamp(_dataPosition / (double)_dataLength, 0.0, 1.0);

    /// <summary>
    /// WAV を開き、data チャンク先頭までシークしたリーダーを返します。
    /// </summary>
    /// <param name="path">開く WAV ファイルパス。</param>
    /// <returns>data チャンクから順次読めるストリームリーダー。</returns>
    public static WavPcmStreamReader Open(string path)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var reader = new BinaryReader(stream);
        try
        {
            var riff = Encoding.ASCII.GetString(reader.ReadBytes(4));
            if (riff != "RIFF")
            {
                throw new InvalidDataException("Not a RIFF file.");
            }

            reader.ReadInt32();
            var wave = Encoding.ASCII.GetString(reader.ReadBytes(4));
            if (wave != "WAVE")
            {
                throw new InvalidDataException("Not a WAVE file.");
            }

            short channels = 0;
            short bitsPerSample = 0;
            var sampleRate = 0;
            long dataStart = -1;
            long dataLength = -1;

            while (stream.Position + 8 <= stream.Length)
            {
                var chunkId = Encoding.ASCII.GetString(reader.ReadBytes(4));
                var chunkSize = reader.ReadInt32();
                var chunkDataPos = stream.Position;
                if (chunkId == "fmt ")
                {
                    var format = reader.ReadInt16();
                    channels = reader.ReadInt16();
                    sampleRate = reader.ReadInt32();
                    reader.ReadInt32();
                    reader.ReadInt16();
                    bitsPerSample = reader.ReadInt16();
                    var remaining = chunkSize - 16;
                    if (remaining > 0)
                    {
                        reader.ReadBytes(remaining);
                    }

                    if (format != 1 || bitsPerSample != 16 || channels is not (1 or 2))
                    {
                        throw new InvalidDataException("Expected 16-bit mono or stereo PCM WAV.");
                    }
                }
                else if (chunkId == "data")
                {
                    dataStart = chunkDataPos;
                    dataLength = Math.Max(0, chunkSize);
                    stream.Position = chunkDataPos + chunkSize;
                    if ((chunkSize & 1) != 0 && stream.Position < stream.Length)
                    {
                        stream.Position += 1;
                    }
                }
                else
                {
                    stream.Position = chunkDataPos + Math.Max(0, chunkSize);
                    if ((chunkSize & 1) != 0 && stream.Position < stream.Length)
                    {
                        stream.Position += 1;
                    }
                }
            }

            if (dataStart < 0 || dataLength < 0 || channels == 0 || sampleRate <= 0)
            {
                throw new InvalidDataException("WAV data chunk not found.");
            }

            return new WavPcmStreamReader(stream, reader, channels, sampleRate, dataStart, dataLength);
        }
        catch
        {
            reader.Dispose();
            stream.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 最大 frameCount フレームを読み、Complex の L/R 配列を返します。
    /// </summary>
    /// <param name="frameCount">読み取る最大フレーム数。</param>
    /// <param name="left">読み取った左チャネルサンプル列。</param>
    /// <param name="right">読み取った右チャネルサンプル列（モノラル時は空）。</param>
    /// <returns>1 フレーム以上読めたとき true。EOF または不正時は false。</returns>
    public bool TryRead(int frameCount, out Complex[] left, out Complex[] right)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        left = Array.Empty<Complex>();
        right = Array.Empty<Complex>();
        if (frameCount <= 0 || _dataPosition >= _dataLength)
        {
            return false;
        }

        var bytesPerFrame = _channels * 2;
        var remainingFrames = (int)Math.Min(frameCount, (_dataLength - _dataPosition) / bytesPerFrame);
        if (remainingFrames <= 0)
        {
            return false;
        }

        var byteCount = remainingFrames * bytesPerFrame;
        var raw = _reader.ReadBytes(byteCount);
        if (raw.Length < bytesPerFrame)
        {
            _dataPosition = _dataLength;
            return false;
        }

        var frames = raw.Length / bytesPerFrame;
        _dataPosition += frames * bytesPerFrame;
        left = new Complex[frames];
        if (_channels == 1)
        {
            for (var i = 0; i < frames; i++)
            {
                var o = i * 2;
                var s = (short)(raw[o] | (raw[o + 1] << 8));
                left[i] = new Complex(s / (double)short.MaxValue, 0.0);
            }

            right = Array.Empty<Complex>();
            return true;
        }

        right = new Complex[frames];
        for (var i = 0; i < frames; i++)
        {
            var o = i * 4;
            var l = (short)(raw[o] | (raw[o + 1] << 8));
            var r = (short)(raw[o + 2] | (raw[o + 3] << 8));
            left[i] = new Complex(l / (double)short.MaxValue, 0.0);
            right[i] = new Complex(r / (double)short.MaxValue, 0.0);
        }

        return true;
    }

    /// <summary>
    /// BinaryReader と基底 FileStream を解放します。
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _reader.Dispose();
        _stream.Dispose();
    }
}


