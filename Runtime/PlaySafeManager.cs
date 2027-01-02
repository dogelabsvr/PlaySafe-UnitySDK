using System;
using System.Collections;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Android;
using UnityEngine.Networking;
using Debug = UnityEngine.Debug;
#if PHOTON_VOICE_DEFINED
    using Photon.Voice;
    using Photon.Voice.Unity;
#endif
using JetBrains.Annotations;

namespace _DL.PlaySafe
{
    public class PlaySafeManager : MonoBehaviour
    {
        [Header("Logging")]
        [SerializeField] private PlaySafeLogLevel logLevel = PlaySafeLogLevel.Info;
        
        private const string PlaysafeBaseURL = "https://dl-voice-ai.dogelabs.workers.dev";
        private const string VoiceModerationEndpoint = "/products/moderation";
        private const string DevBaseEndpoint = "/dev";
        private const string ReportEndpoint = "/products/moderation";
        
        #region Singleton & Initialization

        public static PlaySafeManager Instance;

        private bool _isInitialized = false;
        private bool _isPlayerDev = false;
        private bool _isFetchingPlayerDevStatus = false;
        private bool _loggedNotInitialized = false;
        private bool _loggedNoMicPermission = false;

        /// <summary>
        /// Must be set to a delegate that returns whether recording is permitted.
        /// </summary>
        public Func<bool> CanRecord { private get; set; }

        /// <summary>
        /// Must be set to provide telemetry data.
        /// </summary>
        public Func<AudioEventRequestData> GetTelemetry { private get; set; }

        /// <summary>
        /// Called when an action is returned from voice moderation.
        /// </summary>
        public Action<ActionItem, DateTime> OnPolicyViolationEvent { private get; set; }

        private float _playerSessionIntervalInSeconds = 60;

        /// <summary>
        /// Call this method to initialize the voice AI moderation system.
        /// </summary>
        public void Initialize()
        {
            Instance = this;

            if (CanRecord == null)
            {
                LogError("Must set CanRecord delegate before initializing");
                return;
            }

            if (GetTelemetry == null)
            {
                LogError("Must set GetTelemetry delegate before initializing");
                return;
            }

            if (_isInitialized)
            {
                LogError("PlaySafeManager is already initialized");
                return;
            }

            _isInitialized = true;
            Setup();

            // Invoke the initialization callback if set
            OnPlaySafeInitialized?.Invoke(this);

            Log($"<color=#00FF00>PlaySafeManager is running!</color>");
        }



        /// <summary>
        /// Called when PlaySafeManager is successfully initialized.
        /// </summary>
        public Action<PlaySafeManager> OnPlaySafeInitialized { get; set; }

        private void Setup()
        {
            StartCoroutine(GetProductAIConfig());
            // Started here rather than in Start: both read GetTelemetry, which Initialize requires.
            StartCoroutine(SendSessionPulseCoroutine());
            StartCoroutine(GetIsPlayerDevCoroutine());
            _lastRecording.Restart();
        }

        #endregion

        #region Inspector & Debug Fields

        [Header("Configuration")]
        [SerializeField] private bool debugEnableRecord = false;
        [SerializeField] private string appKey;
        // Default is deliberately near digital-silence. Photon's post-AGC/noise-suppression output often peaks
        // well below 0.02 even during normal speech, so a loud-voice threshold would drop legitimate audio.
        // Remote config can still override via config.AudioSilenceThreshold.
        private float _silenceThreshold = 0.001f;

        public int sampleRate = 24000;
        public int channelCount = 1;
        public bool isUsingExistingUnityMic = false;

        [Tooltip("Ignore remote-config sampling and record every chance. Still gated by CanRecord.")]
        public bool alwaysModerate = false;

        [Header("Debug Information - Not For Editing Purposes")]
        [SerializeField, Tooltip("Indicates whether microphone permission has been granted.")]
        private bool hasPermission = false;
        [SerializeField, Tooltip("Selected microphone.")]
        private string selectedMicrophone = "Not set";
        [SerializeField, Tooltip("Indicates whether recording is currently active.")]
        private bool isMicRecording = false;
        [SerializeField, Tooltip("Indicates whether dev wants to record via ShouldRecord().")]
        private bool shouldRecord = false;
        [SerializeField, Tooltip("Number of microphone devices detected.")]
        private int microphoneDevicesCount = 0;

        #endregion

        #region Recording Fields

        private AudioClip _audioClipRecording;
        private bool _isRecording = false;
        private Stopwatch _lastRecording = new Stopwatch();
        private const int RecordingDurationSeconds = 10;
        private int _recordingIntermissionSeconds = 60;  // May be updated from remote config

        #if PHOTON_VOICE_DEFINED
        private PhotonPlaySafeProcessor _photonPlaySafeProcessor;
        private WeakReference<LocalVoice> _attachedVoice;
        private bool _photonProcessorAttached = false;
        private long _appendPausedDropCount = 0;
        #endif

        // AppendToBuffer runs on Photon's encoder thread while the main thread takes and
        // replaces the buffer, so these are only touched under _bufferLock.
        private readonly object _bufferLock = new object();
        private float[] _audioBuffer = Array.Empty<float>();
        private int _sampleIndex = 0;
        // The buffer of the last clip sent, for the next recording: it is about 2 MB at 48 kHz.
        private float[] _spareBuffer;

        // Captured in StartRecording, while CanRecord guarantees a user in a room. The clip is
        // sent after the window closes, when the player may already have left that room.
        private AudioEventRequestData _recordingTelemetry;

        // Pause/Resume recording fields
        private bool _isPaused = false;
        private bool _previousCanRecordState = false;
        private Stopwatch _activeRecordingTime = new Stopwatch();
        private Stopwatch _pauseTimer = new Stopwatch();
        private const int PauseTimeoutSeconds = 30;
        private const int MinimumAudioDurationSeconds = 1;
        private const string OpusModerationEndpoint = "/products/moderation/opus";
        private const string SpeakerAgeOpusEndpoint = "/products/moderation/speaker-age/opus";
        private const int SpeakerAgeRequestTimeoutSeconds = 30;
        private const int OpusSampleRate = 16000;

        #endregion

        #region Custom Auth
        private bool _hasCustomAuth = false;
        private string _authToken = null;
        private readonly PlaySafePlayerToken _playerToken = new PlaySafePlayerToken();
        private Func<Task<string>> _playerTokenProvider;
        private float _speakerAgeRetryAt;

        #endregion 

        #region Unity Lifecycle
        private void Start() {
            Application.wantsToQuit += OnWantsToQuit;
        }

        private void Update()
        {
            UpdateDebugInfo();
            RefreshPlayerTokenIfDue();

            // These run every frame until the condition clears, so log only on the transition.
            if (!_isInitialized)
            {
                if (!_loggedNotInitialized)
                {
                    _loggedNotInitialized = true;
                    Debug.Log("PlaySafeManager is not initialized");
                }
                return;
            }

            if (!HasMicrophonePermission())
            {
                if (!_loggedNoMicPermission)
                {
                    _loggedNoMicPermission = true;
                    Debug.Log("PlaySafeManager no microphone permissions");
                }
                return;
            }
            _loggedNoMicPermission = false;

            // Track CanRecord state for transition detection
            bool currentCanRecord = CanRecord();

            // State transitions: Recording -> Paused (when CanRecord becomes false)
        if (_isRecording && !_isPaused && !currentCanRecord && !Application.isEditor)
            {
                Log($"[StateMachine] RECORDING -> PAUSED (CanRecord became false, accumulated: {GetAccumulatedAudioDuration():F1}s)");
                PauseRecording();
            }
            // State transitions: Paused -> Recording (when CanRecord becomes true)
            else if (_isRecording && _isPaused && currentCanRecord)
            {
                // A clip is labelled with the room it started in, so it must not carry on into another room.
                if (GetTelemetry().RoomId != _recordingTelemetry.RoomId)
                {
                    bool hasMinimumAudio = GetAccumulatedAudioDuration() >= MinimumAudioDurationSeconds;
                    Log($"[StateMachine] PAUSED -> {(hasMinimumAudio ? "SEND" : "DISCARD")} (room changed, {GetAccumulatedAudioDuration():F1}s of audio)");
                    StopRecording(hasMinimumAudio);
                }
                else
                {
                    Log($"[StateMachine] PAUSED -> RECORDING (CanRecord became true, total pause time: {_pauseTimer.Elapsed.TotalSeconds:F1}s)");
                    ResumeRecording();
                }
            }

            // Check total pause time: if cumulative pause time exceeds threshold, stop and send what we have
            // This prevents exploit where user rapidly toggles mute to avoid accumulating 10s of audio
            // Checked regardless of current state (recording/paused) - if total pause time hits threshold, send immediately
            if (_isRecording && _pauseTimer.Elapsed.TotalSeconds >= PauseTimeoutSeconds)
            {
                bool hasMinimumAudio = GetAccumulatedAudioDuration() >= MinimumAudioDurationSeconds;
                if (hasMinimumAudio)
                {
                    Log($"[StateMachine] -> SEND (total pause time {_pauseTimer.Elapsed.TotalSeconds:F1}s >= {PauseTimeoutSeconds}s threshold, sending {GetAccumulatedAudioDuration():F1}s of audio)");
                }
                else
                {
                    Log($"[StateMachine] -> DISCARD (total pause time {_pauseTimer.Elapsed.TotalSeconds:F1}s >= {PauseTimeoutSeconds}s threshold, discarding {GetAccumulatedAudioDuration():F1}s of audio - below {MinimumAudioDurationSeconds}s minimum)");
                }
                StopRecording(hasMinimumAudio);
            }

            // Check if accumulated audio reached target duration (applies to both Recording and Paused states)
            if (_isRecording && GetAccumulatedAudioDuration() >= RecordingDurationSeconds)
            {
                string currentState = _isPaused ? "PAUSED" : "RECORDING";
                Log($"[StateMachine] {currentState} -> SEND (target duration {RecordingDurationSeconds}s reached)");
                StopRecording(true);
            }

            // Start new recording if conditions are met
            if (ShouldRecord() && !_isRecording)
            {
                Log("[StateMachine] IDLE -> RECORDING (ShouldRecord() returned true)");
                StartRecording();
            }

            _previousCanRecordState = currentCanRecord;
        }

        #endregion

        #region Debug Helpers

        private void UpdateDebugInfo()
        {
            if (Application.isEditor)
            {
                hasPermission = HasMicrophonePermission();
                isMicRecording = _isRecording;
                shouldRecord = ShouldRecord();
                microphoneDevicesCount = hasPermission && !isUsingExistingUnityMic ? GetMicrophoneDeviceCount() : 0;
                if (hasPermission && microphoneDevicesCount > 0)
                {
                    selectedMicrophone = GetDefaultMicrophone();
                }
            }
        }

        #endregion

        #region Photon Specific
        #if PHOTON_VOICE_DEFINED

        public void SetupPhotonVoice(PhotonVoiceCreatedParams voiceCreatedParams) =>
            TrySetupPhotonVoice(voiceCreatedParams);

        /// <summary>Attach once per outgoing voice, including native PCM16 inputs.</summary>
        public bool TrySetupPhotonVoice(PhotonVoiceCreatedParams data)
        {
            var voice = data?.Voice;
            if (!(voice is LocalVoiceAudioFloat || voice is LocalVoiceAudioShort)) return false;
            if (_attachedVoice != null && _attachedVoice.TryGetTarget(out var current) && current == voice)
                return true;

            // PhotonVoiceCreated may be delivered before this component's Start.
            if (_photonPlaySafeProcessor == null)
                _photonPlaySafeProcessor = new PhotonPlaySafeProcessor { playSafeManager = this };

            channelCount = voice.Info.Channels;
            sampleRate = voice.Info.SamplingRate;
            if (voice is LocalVoiceAudioFloat floats)
                floats.AddPostProcessor(_photonPlaySafeProcessor);
            else
                ((LocalVoiceAudioShort)voice).AddPostProcessor(new PhotonShortPlaySafeProcessor(_photonPlaySafeProcessor));
            _attachedVoice = new WeakReference<LocalVoice>(voice);
            _photonProcessorAttached = true;
            return true;
        }
        #endif

        #endregion

        #region Microphone & Recording Helpers

        public int GetRecordingDuration ()
        {
            return RecordingDurationSeconds;
        }

        private bool HasMicrophonePermission()
        {
            return Permission.HasUserAuthorizedPermission(Permission.Microphone);
        }

        private int GetMicrophoneDeviceCount()
        {
            return Microphone.devices.Length;
        }

        private string GetDefaultMicrophone()
        {
            return (Microphone.devices.Length > 0) ? Microphone.devices[0] : "Not set";
        }

        /// <summary>
        /// Returns true if recording should be started.
        /// </summary>
        private bool ShouldRecord()
        {
            var totalSeconds = _lastRecording.Elapsed.TotalSeconds;
            return PlaySafeRecordingDecision.ShouldRecord(
                alwaysModerate: alwaysModerate,
                isEditorDebugRecord: Application.isEditor && debugEnableRecord,
                isRecording: _isRecording,
                secondsSinceLastRecording: totalSeconds,
                recordingIntermissionSeconds: _recordingIntermissionSeconds,
                canRecord: CanRecord);
        }

        /// <summary>
        /// Public method to manually toggle recording.
        /// </summary>
        public void ToggleRecording()
        {
            if (_isRecording)
            {
                StopRecording();
            }
            else
            {
                StartRecording();
            }
        }

        private readonly CaptureReadiness _capture = new CaptureReadiness();
        private static readonly Func<string[]> EnumerateDevices = () => Microphone.devices;

        private void StartRecording()
        {
            // Permission can arrive after initialization. Do not probe on setup or poll
            // Microphone.devices every frame while Android brings the device online.
            double now = UnityEngine.Time.realtimeSinceStartupAsDouble;
            if (!_capture.CanAttempt(HasMicrophonePermission(), now)) return;
            if (!CaptureReadiness.TrySelectInput(isUsingExistingUnityMic, EnumerateDevices, out var mic))
            {
                if (_capture.RetryLater(now)) LogWarning("PlaySafeManager: waiting for microphone");
                return;
            }

            _recordingTelemetry = GetTelemetry();
            if (!isUsingExistingUnityMic)
            {
                // For Unity Microphone path: set sample rate and create buffer
                sampleRate = OpusSampleRate;
                channelCount = 1;

                // Verify device supports 48kHz; audio will still encode if not, just at lower quality
                Microphone.GetDeviceCaps(mic, out int minFreq, out int maxFreq);
                bool supports48k = (minFreq == 0 && maxFreq == 0) || (OpusSampleRate >= minFreq && OpusSampleRate <= maxFreq);
                if (!supports48k)
                    LogWarning($"Microphone does not support {OpusSampleRate}Hz. Recording at device default. Opus quality may be reduced.");

                _audioClipRecording =
                    Microphone.Start(mic, false, RecordingDurationSeconds, sampleRate);
                if (_audioClipRecording == null)
                {
                    if (_capture.RetryLater(now)) LogWarning("PlaySafeManager: could not start microphone");
                    return;
                }
            }

            // Create buffer for both paths (Unity Mic and Photon use the same buffer)
            CreateNewBuffer();

            #if PHOTON_VOICE_DEFINED
            if (isUsingExistingUnityMic)
            {
                _photonPlaySafeProcessor?.ResetStats();
                Interlocked.Exchange(ref _appendPausedDropCount, 0);
            }
            #endif

            _capture.Started();
            _isRecording = true;
            _isPaused = false;
            _lastRecording.Restart();
            _activeRecordingTime.Restart();
            _pauseTimer.Reset();

            Log($"[StateMachine] Recording started - mode: {(isUsingExistingUnityMic ? "Photon" : "UnityMic")}, sampleRate: {sampleRate}, channels: {channelCount}");
        }

        private void PauseRecording()
        {
            if (!_isRecording || _isPaused)
                return;

            _isPaused = true;
            _activeRecordingTime.Stop();
            _pauseTimer.Start(); // Continue accumulating total pause time (not reset)

            if (!isUsingExistingUnityMic)
            {
                // For Unity Microphone: extract recorded samples to buffer, then stop microphone
                string mic = GetDefaultMicrophone();
                int currentPosition = Microphone.GetPosition(mic);

                if (currentPosition > 0 && _audioClipRecording != null)
                {
                    // Extract samples from the AudioClip
                    float[] samples = new float[currentPosition];
                    _audioClipRecording.GetData(samples, 0);
                    CopyToBuffer(samples);

                    Log($"[StateMachine] PauseRecording: extracted {samples.Length} samples from Unity Microphone");
                }

                Microphone.End(mic);
            }
            // For Photon path: AppendToBuffer will check _isPaused and skip appending

            Log($"[StateMachine] Recording PAUSED - accumulated audio: {GetAccumulatedAudioDuration():F1}s, samples in buffer: {_sampleIndex}");
        }

        private void ResumeRecording()
        {
            if (!_isRecording || !_isPaused)
                return;

            _isPaused = false;
            _pauseTimer.Stop(); // Stop but preserve total pause time (for cumulative tracking)
            _activeRecordingTime.Start();

            if (!isUsingExistingUnityMic)
            {
                // For Unity Microphone: start fresh recording (will continue accumulating to same buffer)
                string mic = GetDefaultMicrophone();
                _audioClipRecording = Microphone.Start(mic, false, RecordingDurationSeconds, sampleRate);
                Log("[StateMachine] ResumeRecording: Unity Microphone restarted");
            }
            // For Photon path: AppendToBuffer will resume appending since _isPaused is now false

            Log($"[StateMachine] Recording RESUMED - continuing from {GetAccumulatedAudioDuration():F1}s, samples in buffer: {_sampleIndex}");
        }
        
        private void CreateNewBuffer ()
        {
            int length = sampleRate * channelCount * RecordingDurationSeconds; // 10 seconds of audio
            lock (_bufferLock)
            {
                // Old samples may remain in a reused buffer; only the first _sampleIndex values are ever read.
                _sampleIndex = 0;
                if (_audioBuffer.Length == length)
                    return;
                _audioBuffer = _spareBuffer != null && _spareBuffer.Length == length ? _spareBuffer : new float[length];
                _spareBuffer = null;
            }
        }

        /// <summary>
        /// Called by PhotonPlaySafeProcessor on Photon's encoder thread.
        /// </summary>
        public void AppendToBuffer(float[] newData)
        {
            // Guard: only append when actively recording (not paused, not stopped)
            if (!_isRecording) return;
            if (_isPaused)
            {
                #if PHOTON_VOICE_DEFINED
                Interlocked.Increment(ref _appendPausedDropCount);
                #endif
                return;
            }
            CopyToBuffer(newData);
        }

        // Appends as much as fits: the buffer is sized for the whole 10s window.
        private void CopyToBuffer(float[] samples)
        {
            lock (_bufferLock)
            {
                int count = Math.Min(samples.Length, _audioBuffer.Length - _sampleIndex);
                if (count <= 0) return;
                Array.Copy(samples, 0, _audioBuffer, _sampleIndex, count);
                _sampleIndex += count;
            }
        }

        // The send owns the buffer until it calls ReturnBuffer. Photon may still append until _isRecording
        // flips: with an empty buffer in place, CopyToBuffer drops those samples.
        private float[] TakeBuffer(out int sampleCount)
        {
            lock (_bufferLock)
            {
                float[] samples = _audioBuffer;
                sampleCount = _sampleIndex;
                _audioBuffer = Array.Empty<float>();
                _sampleIndex = 0;
                return samples;
            }
        }

        private void ReturnBuffer(float[] samples)
        {
            lock (_bufferLock)
                _spareBuffer = samples;
        }
        
        /// <summary>
        /// Returns the accumulated audio duration in seconds.
        /// Uses the active recording time stopwatch which only runs while actively recording (not paused).
        /// </summary>
        private double GetAccumulatedAudioDuration()
        {
            return _activeRecordingTime.Elapsed.TotalSeconds;
        }

        private void StopRecording(bool shouldSendAudioClip = true)
        {
            if (!_isRecording)
                return;

            // For Unity Microphone path: extract any remaining samples if not paused
            if (!isUsingExistingUnityMic && !_isPaused)
            {
                string mic = GetDefaultMicrophone();
                int currentPosition = Microphone.GetPosition(mic);

                if (currentPosition > 0 && _audioClipRecording != null)
                {
                    float[] samples = new float[currentPosition];
                    _audioClipRecording.GetData(samples, 0);
                    CopyToBuffer(samples);
                }

                Microphone.End(mic);
            }

            // Send even without focus: dropping unfocused clips let players say something and then
            // open the system menu so the clip was discarded instead of moderated.
            if (shouldSendAudioClip)
            {
                float[] samples = TakeBuffer(out int sampleCount);
                if (sampleCount == 0)
                {
                    ReturnBuffer(samples);
                    LogEmptyWindow();
                }
                else
                {
                    Log($"[StateMachine] StopRecording: SENDING {GetAccumulatedAudioDuration():F1}s of audio ({sampleCount} samples) for processing");
                    StartCoroutine(SendOpusForAnalysisCoroutine(samples, sampleCount, sampleRate, channelCount, _recordingTelemetry));
                }
            }
            else
            {
                LogWarning($"[StateMachine] StopRecording: DISCARDED - shouldSendAudioClip={shouldSendAudioClip}, audio={GetAccumulatedAudioDuration():F1}s");
            }

            // Reset all recording state
            _isRecording = false;
            _isPaused = false;
            _activeRecordingTime.Reset();
            _pauseTimer.Reset();
            Log("[StateMachine] Recording STOPPED - state reset to IDLE");
        }
        
        public void _ToggleRecording()
        {
            if (_isRecording)
            {
                StopRecording();
            }
            else
            {
                StartRecording();
            }
        }

        #endregion

        #region URL Helper
        
        /// <summary>
        /// Adds the authentication token to the URL as a query parameter if custom auth is enabled.
        /// </summary>
        /// <param name="url">The URL to add the token to</param>
        /// <returns>The URL with the token added if custom auth is enabled, otherwise the original URL</returns>
        private string AddTokenToUrl(string url)
        {
            if (!_hasCustomAuth || string.IsNullOrEmpty(_authToken))
                return url;
            
            // Check if the URL already has query parameters
            string separator = url.Contains("?") ? "&" : "?";
            return $"{url}{separator}token={Uri.EscapeDataString(_authToken)}";
        }
        
        private void SetAuthHeaders(UnityWebRequest www)
        {
            www.SetRequestHeader("Authorization", "Bearer " + appKey);

            // SendApiRequest is public and takes any URL; the player's token is only ever for PlaySafe.
            if (_playerToken.Value != null && www.url.StartsWith(PlaysafeBaseURL + "/", StringComparison.Ordinal))
                www.SetRequestHeader(PlaySafePlayerToken.HeaderName, _playerToken.Value);
        }

        private void NoteRefusedPlayerToken(UnityWebRequest www)
        {
            if (www.responseCode == 401)
                _playerToken.OnRefused(www.GetRequestHeader(PlaySafePlayerToken.HeaderName), Time.realtimeSinceStartupAsDouble);
        }

        #endregion

        #region Audio Processing

        #endregion

        #region Web Requests

        /// <summary>
        /// Prepares a WWWForm with telemetry data.
        /// </summary>
        private WWWForm SetupForm(AudioEventRequestData telemetry)
        {
            WWWForm form = new WWWForm();

            form.AddField("userId", telemetry.UserId);
            // Null when there is no room, e.g. a text send or a debug recording outside a match.
            if (telemetry.RoomId != null)
            {
                form.AddField("roomId", telemetry.RoomId);
            }
            form.AddField("source", ModerationSource.UNITY_SDK.Value);
            form.AddField("platform", ModerationPlatform.IN_GAME.Value);
            form.AddField("language", Application.systemLanguage.ToString());
            
            if(telemetry.UserName != null) 
            {
                form.AddField("username", telemetry.UserName);
            }

            return form;
        }

        WaitForEndOfFrame WaitForEndOfFrame = new WaitForEndOfFrame();
        
        // Counts uploads that are still encoding or in flight, so a quit can wait for them.
        private int _pendingUploadCount = 0;

        /// <summary>
        /// Stops the current recording and sends what has been buffered so far, so audio isn't lost
        /// when the app loses focus, is paused or quits before the 10s window fills.
        /// </summary>
        private void FlushBufferedAudio(string reason)
        {
            if (!_isRecording)
                return;

            // Below the minimum, keep buffering: the normal 10s / pause-timeout path sends it later.
            if (GetAccumulatedAudioDuration() < MinimumAudioDurationSeconds)
            {
                Log($"[StateMachine] Not flushing ({reason}, {GetAccumulatedAudioDuration():F1}s of audio < {MinimumAudioDurationSeconds}s)");
                return;
            }

            Log($"[StateMachine] -> SEND ({reason}, {GetAccumulatedAudioDuration():F1}s of audio)");
            StopRecording(true);
        }

        private void LogEmptyWindow()
        {
            #if PHOTON_VOICE_DEFINED
            if (isUsingExistingUnityMic)
            {
                // Photon may not have delivered any frames in this window (voice not yet active, muted,
                // between recorder sessions, etc.). Skip the upload quietly and surface the Photon
                // processor counters at Log level for debugging.
                var stats = _photonPlaySafeProcessor != null
                    ? _photonPlaySafeProcessor.GetStatsSnapshot()
                    : default;
                long pausedDrops = Interlocked.Read(ref _appendPausedDropCount);
                Log($"PlaySafeManager: No audio samples recorded in Photon window, skipping upload. " +
                    $"[photonProcessorAttached={_photonProcessorAttached}, processorCalls={stats.ProcessCallCount}, " +
                    $"totalSamples={stats.TotalSamplesSeen}, nonSilentSamples={stats.NonSilentSampleCount}, " +
                    $"appendPausedDrops={pausedDrops}]");
                return;
            }
            #endif
            Log("PlaySafeManager: No audio samples recorded, skipping upload.");
        }

        private struct EncodedClip
        {
            public float Peak;
            public bool IsSilent, IsUnsupportedRate;
            public byte[] Blob;
            public int PacketCount, MonoSampleCount;
        }

        // Runs on a worker thread. Owns the buffer and hands it back for the next recording, whatever happens.
        private EncodedClip EncodeClip(float[] samples, int sampleCount, int sampleRate, int channels, float silenceThreshold)
        {
            try
            {
                var clip = new EncodedClip();
                for (int i = 0; i < sampleCount; i++)
                {
                    float abs = Math.Abs(samples[i]);
                    if (abs > clip.Peak) clip.Peak = abs;
                }
                clip.IsSilent = clip.Peak <= silenceThreshold;
                // Reject other rates before the encoder throws.
                clip.IsUnsupportedRate = !PlaySafeOpusEncoder.IsSupportedSampleRate(sampleRate);
                if (clip.IsSilent || clip.IsUnsupportedRate)
                    return clip;

                // Photon may deliver multi-channel (interleaved) audio.
                float[] mono = PlaySafeOpusEncoder.DownmixToMono(samples, sampleCount, channels, out clip.MonoSampleCount);
                (clip.Blob, clip.PacketCount) = PlaySafeOpusEncoder.Encode(mono, clip.MonoSampleCount, sampleRate);
                return clip;
            }
            finally
            {
                ReturnBuffer(samples);
            }
        }

        private bool _loggedNativeEncoderFailure;

        private void LogNativeEncoderFailureOnce()
        {
            string failure = PlaySafeOpusEncoder.NativeFailure;
            if (failure == null || _loggedNativeEncoderFailure)
                return;
            _loggedNativeEncoderFailure = true;
            LogWarning($"PlaySafeManager: The native Opus encoder is not usable, so clips use the slower managed one: {failure}");
        }

        // Takes everything it sends as arguments, captured when the window closed, so a room change,
        // a Photon voice teardown or the next window can't alter a clip that is still encoding.
        private IEnumerator SendOpusForAnalysisCoroutine(float[] samples, int sampleCount, int sampleRate, int channels,
            AudioEventRequestData telemetry)
        {
            _pendingUploadCount++;
            // finally also runs when the send fails, so a quit never waits on an upload that died.
            try
            {
                // On a worker thread, so the Unity main thread doesn't freeze: the peak scan alone reads 480,000
                // samples, and encoding can take seconds on lower-end Android without a native encoder. The
                // coroutine polls IsCompleted with `yield return null`, so frame ticks continue meanwhile.
                float silenceThreshold = _silenceThreshold;
                Task<EncodedClip> encodeTask =
                    RunOffMainThread(() => EncodeClip(samples, sampleCount, sampleRate, channels, silenceThreshold));

                while (!encodeTask.IsCompleted)
                    yield return null;

                if (encodeTask.IsFaulted)
                {
                    LogError($"PlaySafeManager: Opus encode failed: {encodeTask.Exception?.GetBaseException().Message}");
                    yield break;
                }

                EncodedClip clip = encodeTask.Result;
                if (clip.IsSilent)
                {
                    // The peak is logged so the actual audio level is visible when tuning _silenceThreshold
                    // (e.g. via remote config).
                    Log($"PlaySafeManager: Audio below silence threshold (peak={clip.Peak:F5}, threshold={silenceThreshold:F5}). Skipping Opus upload.");
                    yield break;
                }

                if (clip.IsUnsupportedRate)
                {
                    LogError($"PlaySafeManager: Unsupported sampleRate {sampleRate}Hz for Opus encoder. " +
                             "Expected 16000, 24000, or 48000. Configure Photon Recorder.SamplingRate accordingly.");
                    yield break;
                }

                LogNativeEncoderFailureOnce();

                byte[] opusBlob = clip.Blob;
                int packetCount = clip.PacketCount;

                if (packetCount == 0)
                {
                    LogError("PlaySafeManager: Opus encoder produced 0 packets.");
                    yield break;
                }

                WWWForm form = SetupForm(telemetry);
                form.AddBinaryData("opusChunks", opusBlob, "audio.opus", "application/octet-stream");
                form.AddField("packetCount", packetCount);
                form.AddField("sampleRate", sampleRate);
                form.AddField("channels", 1);
                form.AddField("estimatedDuration", Math.Max(1, clip.MonoSampleCount / sampleRate));

                yield return WaitForEndOfFrame;

                yield return StartCoroutine(SendFormCoroutine(AddTokenToUrl(OpusModerationEndpoint), form));
            }
            finally
            {
                _pendingUploadCount--;
            }
        }

        public IEnumerator SendTextForAnalysisCoroutine(string text)
        {
            AudioEventRequestData telemetry = GetTelemetry();
            yield return WaitForEndOfFrame;
            WWWForm form = SetupForm(telemetry);
            form.AddField("text", text);
            yield return StartCoroutine(SendFormCoroutine(AddTokenToUrl(VoiceModerationEndpoint), form));
        }

        private IEnumerator SendFormCoroutine(string endpoint, WWWForm form)
        {
            using (UnityWebRequest www = UnityWebRequest.Post(PlaysafeBaseURL + endpoint, form))
            {
                SetAuthHeaders(www);
                yield return www.SendWebRequest();
                NoteRefusedPlayerToken(www);

                if (www.result != UnityWebRequest.Result.Success)
                {
                    LogError($"PlaySafeManager: {www.error}");
                    // The body says why the backend refused the upload; keep it at error level, but bounded.
                    string errorBody = www.downloadHandler?.text;
                    if (!string.IsNullOrEmpty(errorBody))
                        LogError($"PlaySafeManager: {errorBody.Substring(0, Math.Min(errorBody.Length, 1024))}");
                }
                else
                {
                    yield return WaitForEndOfFrame;
                    ProcessModerationResponse(www.downloadHandler.text);
                }
            }
        }

        private void ProcessModerationResponse(string jsonResponse)
        {
            try
            {
                PlaySafeActionResponse response = JsonConvert.DeserializeObject<PlaySafeActionResponse>(jsonResponse);
                if (response.Ok)
                {
                    Recommendation recommendation = response.Data.Recommendation;
                    DateTime serverTime = DateTime.Parse(response.Data.ServerTime, null, System.Globalization.DateTimeStyles.RoundtripKind).ToUniversalTime();
                    Log($"[ProcessModerationResponse] Server time: {serverTime}");
                    if (recommendation.HasViolation && recommendation.Actions.Count > 0)
                    {

                        OnPolicyViolationEvent?.Invoke(recommendation.Actions[0], serverTime);
                    }
                }
                else
                {
                    Log($"PlaySafeManager: Operation failed: {response.Message}");
                }
            }
            catch (Exception e)
            {
                LogError("PlaySafeManager: Could not parse moderation response."); 
                LogException(e);
            }
        }

        /// <summary>
        /// Adds a moderation event (report, mute, block) against a user via a POST call (async version).
        /// </summary>
        [ItemCanBeNull]
        private async Task<ModerationEventResponse> AddModerationEventAsync(string targetUserId, string eventType, string reason)
        {
            if (!CanStartRequest())
                return null;

            var tcs = new TaskCompletionSource<ModerationEventResponse>();
            StartCoroutine(AddModerationEventCoroutine(targetUserId, eventType, reason, tcs));
            return await tcs.Task;
        }

        private IEnumerator AddModerationEventCoroutine(string targetUserId, string eventType, string reason, TaskCompletionSource<ModerationEventResponse> tcs)
        {
            UnityWebRequest www = null;
            // Also run if Unity stops this coroutine: a throw, a deactivated GameObject or a destroyed one must not leave the awaited task pending.
            Action finish = () =>
            {
                tcs.TrySetResult(null);
                www?.Dispose();
            };
            _inFlightRequests.Add(finish);

            try
            {
                string url = AddTokenToUrl($"{PlaysafeBaseURL}{ReportEndpoint}/{eventType}");

                var reportRequest = new PlayerReportRequest
                {
                    reporterPlayerUserId = GetTelemetry().UserId,
                    targetPlayerUserId = targetUserId,
                    source = ModerationSource.UNITY_SDK.Value,
                    platform = ModerationPlatform.IN_GAME.Value,
                    reason = reason
                };

                string json = JsonConvert.SerializeObject(reportRequest);
                byte[] jsonToSend = new System.Text.UTF8Encoding().GetBytes(json);

                www = new UnityWebRequest(url, "POST");
                www.uploadHandler = new UploadHandlerRaw(jsonToSend);
                www.downloadHandler = new DownloadHandlerBuffer();
                www.SetRequestHeader("Content-Type", "application/json");
                SetAuthHeaders(www);
                www.timeout = DefaultRequestTimeoutSeconds;

                yield return www.SendWebRequest();
                NoteRefusedPlayerToken(www);

                if (www.result != UnityWebRequest.Result.Success)
                {
                    LogError("AddModerationEvent error: " + www.error);
                    Log(www.downloadHandler.text);
                    tcs.SetResult(null);
                }
                else
                {
                    try
                    {
                        Log("PlaySafeManager: Report upload complete!");
                        Log(www.downloadHandler.text);
                        var result = JsonConvert.DeserializeObject<ModerationEventResponse>(www.downloadHandler.text);
                        tcs.SetResult(result);
                    }
                    catch (Exception ex)
                    {
                        LogError("Could not parse add moderation event response.");
                        LogException(ex);
                        tcs.SetResult(null);
                    }
                }
            }
            finally
            {
                _inFlightRequests.Remove(finish);
                finish();
            }
        }

        /// <summary>
        /// Removes a moderation event (report, mute, block) against a user via a POST call (async version).
        /// </summary>
        [ItemCanBeNull]
        private async Task<PlaySafeApiResponse> RemoveModerationEventAsync(string targetUserId, string eventType, string reason)
        {
            if (!CanStartRequest())
                return null;

            var tcs = new TaskCompletionSource<PlaySafeApiResponse>();
            StartCoroutine(RemoveModerationEventCoroutine(targetUserId, eventType, reason, tcs));
            return await tcs.Task;
        }

        /// <summary>
        /// Reports a player.
        /// </summary>
        [ItemCanBeNull]
        public async Task<ModerationEventResponse> ReportPlayerAsync(string targetUserId, string reason = null)
        {
            return await AddModerationEventAsync(targetUserId, ModerationEventType.Report, reason);
        }

        /// <summary>
        /// Undoes a report on a player.
        /// </summary>
        [ItemCanBeNull]
        public async Task<PlaySafeApiResponse> UndoReportPlayerAsync(string targetUserId, string reason = null)
        {
            return await RemoveModerationEventAsync(targetUserId, ModerationEventType.Report, reason);
        }

        /// <summary>
        /// Mutes a player.
        /// </summary>
        [ItemCanBeNull]
        public async Task<ModerationEventResponse> MutePlayerAsync(string targetUserId, string reason = null)
        {
            return await AddModerationEventAsync(targetUserId, ModerationEventType.Mute, reason);
        }

        /// <summary>
        /// Unmutes a player.
        /// </summary>
        [ItemCanBeNull]
        public async Task<PlaySafeApiResponse> UnmutePlayerAsync(string targetUserId, string reason = null)
        {
            return await RemoveModerationEventAsync(targetUserId, ModerationEventType.Mute, reason);
        }

        /// <summary>
        /// Blocks a player.
        /// </summary>
        [ItemCanBeNull]
        public async Task<ModerationEventResponse> BlockPlayerAsync(string targetUserId, string reason = null)
        {
            return await AddModerationEventAsync(targetUserId, ModerationEventType.Block, reason);
        }

        /// <summary>
        /// Unblocks a player.
        /// </summary>
        [ItemCanBeNull]
        public async Task<PlaySafeApiResponse> UnblockPlayerAsync(string targetUserId, string reason = null)
        {
            return await RemoveModerationEventAsync(targetUserId, ModerationEventType.Block, reason);
        }

        private IEnumerator RemoveModerationEventCoroutine(string targetUserId, string eventType, string reason, TaskCompletionSource<PlaySafeApiResponse> tcs)
        {
            UnityWebRequest www = null;
            // Also run if Unity stops this coroutine: a throw, a deactivated GameObject or a destroyed one must not leave the awaited task pending.
            Action finish = () =>
            {
                tcs.TrySetResult(null);
                www?.Dispose();
            };
            _inFlightRequests.Add(finish);

            try
            {
                string url = AddTokenToUrl($"{PlaysafeBaseURL}{ReportEndpoint}/{eventType}/undo");

                var reportRequest = new PlayerReportRequest
                {
                    reporterPlayerUserId = GetTelemetry().UserId,
                    targetPlayerUserId = targetUserId,
                    source = ModerationSource.UNITY_SDK.Value,
                    platform = ModerationPlatform.IN_GAME.Value,
                    reason = reason
                };

                string json = JsonConvert.SerializeObject(reportRequest);
                byte[] jsonToSend = new System.Text.UTF8Encoding().GetBytes(json);

                www = new UnityWebRequest(url, "POST");
                www.uploadHandler = new UploadHandlerRaw(jsonToSend);
                www.downloadHandler = new DownloadHandlerBuffer();
                www.SetRequestHeader("Content-Type", "application/json");
                SetAuthHeaders(www);
                www.timeout = DefaultRequestTimeoutSeconds;

                yield return www.SendWebRequest();
                NoteRefusedPlayerToken(www);

                if (www.result != UnityWebRequest.Result.Success)
                {
                    LogError("RemoveModerationEvent error: " + www.error);
                    Log(www.downloadHandler.text);
                    tcs.SetResult(null);
                }
                else
                {
                    try
                    {
                        Log("PlaySafeManager: Remove moderation event complete!");
                        Log(www.downloadHandler.text);
                        var result = JsonConvert.DeserializeObject<PlaySafeApiResponse>(www.downloadHandler.text);
                        tcs.SetResult(result);
                    }
                    catch (Exception ex)
                    {
                        LogError("Could not parse remove moderation event response.");
                        LogException(ex);
                        tcs.SetResult(null);
                    }
                }
            }
            finally
            {
                _inFlightRequests.Remove(finish);
                finish();
            }
        }

        private void OnApplicationFocus(bool hasFocus)
        {
            // Send now: losing focus (system menu, headset off) often comes right before
            // a pause or quit, which would otherwise lose the buffered audio.
            if (!hasFocus && !Application.isEditor)
            {
                FlushBufferedAudio("app lost focus");
            }

            // Before Initialize there is no GetTelemetry; Setup fetches dev status the first time.
            if (hasFocus && _isInitialized)
            {
                StartCoroutine(GetIsPlayerDevCoroutine());
            }
        }

        private void OnApplicationPause(bool pauseStatus)
        {
            // The upload resumes with the app if it is paused before the request finishes.
            if (pauseStatus && !Application.isEditor)
            {
                FlushBufferedAudio("app paused");
            }
        }

        private const float QuitUploadTimeoutSeconds = 3f;
        private bool _isDelayingQuit = false;
        private bool _allowQuit = false;

        // Hold an app-initiated quit briefly so buffered audio is sent instead of lost.
        // Players could otherwise say something and quit before the clip was uploaded.
        private bool OnWantsToQuit()
        {
            if (_allowQuit || Application.isEditor)
                return true;

            FlushBufferedAudio("app quitting");
            if (_pendingUploadCount <= 0)
                return true;

            if (!_isDelayingQuit)
            {
                _isDelayingQuit = true;
                StartCoroutine(QuitAfterPendingUploadsCoroutine());
            }
            return false;
        }

        private IEnumerator QuitAfterPendingUploadsCoroutine()
        {
            float deadline = Time.realtimeSinceStartup + QuitUploadTimeoutSeconds;
            while (_pendingUploadCount > 0 && Time.realtimeSinceStartup < deadline)
                yield return null;

            Log($"PlaySafeManager: Quitting (pending uploads: {_pendingUploadCount})");
            _allowQuit = true;
            Application.Quit();
        }

        private void OnDestroy()
        {
            Application.wantsToQuit -= OnWantsToQuit;
            _inFlightRequests.AbandonAll();
        }
        
        #endregion

        #region Player Sessions
        
        IEnumerator SendSessionPulseCoroutine()
        {
            var wait = new WaitForSecondsRealtime(_playerSessionIntervalInSeconds);
            
            while (true)
            {
                yield return wait; // yields back to Unity; gameplay continues

                AudioEventRequestData telemetry = GetTelemetry();
                var requestBody = new
                {
                    playerUserId = telemetry.UserId,
                    playerUsername = string.IsNullOrEmpty(telemetry.UserName) ? null : telemetry.UserName
                };
                byte[] jsonToSend = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(requestBody));

                using (UnityWebRequest www = new UnityWebRequest(AddTokenToUrl($"{PlaysafeBaseURL}/player/session/pulse"), "POST"))
                {
                    www.uploadHandler = new UploadHandlerRaw(jsonToSend);
                    www.downloadHandler = new DownloadHandlerBuffer();
                    www.SetRequestHeader("Content-Type", "application/json");
                    SetAuthHeaders(www);

                    Debug.Log($"[SendSessionPulse] Sending session pulse");
                    yield return www.SendWebRequest();
                    NoteRefusedPlayerToken(www);

                    if (www.result != UnityWebRequest.Result.Success)
                    {
                        LogError($"SendSessionPulse network error: {www.error}");
                    }
                }
            }
        }
        #endregion
        
        #region Web API Helper Methods

        private const int DefaultRequestTimeoutSeconds = 15;

        private const string InactiveGameObjectError = "Request not sent: the PlaySafeManager GameObject is inactive.";

        // StartCoroutine only logs on an inactive GameObject, and the awaited task would then never complete.
        private bool CanStartRequest()
        {
            if (gameObject.activeInHierarchy)
                return true;

            LogError(InactiveGameObjectError);
            return false;
        }

        // WebGL has no worker threads, so Task.Run would never finish there: the work runs inline instead.
        private static Task<T> RunOffMainThread<T>(Func<T> work)
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            try
            {
                return Task.FromResult(work());
            }
            catch (Exception e)
            {
                return Task.FromException<T>(e);
            }
#else
            return Task.Run(work);
#endif
        }

        private readonly PlaySafeInFlightRequests _inFlightRequests = new PlaySafeInFlightRequests();

        // Deactivating the GameObject stops its coroutines; disabling only the component does not.
        private void OnDisable()
        {
            if (!gameObject.activeInHierarchy)
                _inFlightRequests.AbandonAll();
        }

        public class ApiRequestOptions
        {
            public string Method { get; set; } = "GET";
            public object RequestBody { get; set; } = null;
            // Sent as multipart form data instead of RequestBody when set (POST only).
            internal WWWForm Form { get; set; } = null;
            // False keeps a successful response (a token, an estimate about a person) out of the device log.
            internal bool LogResponseBody { get; set; } = true;
            public string SuccessMessage { get; set; } = null;
            public int TimeoutSeconds { get; set; } = DefaultRequestTimeoutSeconds;
        }

        public class PlaySafeApiResponse<T>
        {
            public bool Success { get; set; }
            public T Data { get; set; }
            public string ErrorMessage { get; set; }
            public string RawResponse { get; set; }
            internal long StatusCode { get; set; }
            internal string RetryAfter { get; set; }
        }

        /// <summary>
        /// Unified API request method that handles both GET and POST requests using UnityWebRequest
        /// </summary>
        /// <typeparam name="T">The expected response type</typeparam>
        /// <param name="url">The API endpoint URL</param>
        /// <param name="options">Request options including method, body, and success message</param>
        /// <returns>A PlaySafeApiResponse containing the result</returns>
        public async Task<PlaySafeApiResponse<T>> SendApiRequest<T>(string url, ApiRequestOptions options = null)
        {
            if (options == null) options = new ApiRequestOptions();

            if (!CanStartRequest())
            {
                return new PlaySafeApiResponse<T> { Success = false, ErrorMessage = InactiveGameObjectError };
            }

            var tcs = new TaskCompletionSource<PlaySafeApiResponse<T>>();
            StartCoroutine(SendApiRequestCoroutine(url, options, tcs, typeof(T)));
            return await tcs.Task;
        }

        private IEnumerator SendApiRequestCoroutine<T>(string url, ApiRequestOptions options, TaskCompletionSource<PlaySafeApiResponse<T>> tcs, System.Type responseType)
        {
            yield return StartCoroutine(SendApiRequestCoroutineWithoutTokenUrl(AddTokenToUrl(url), options, tcs, responseType));
        }

        private IEnumerator SendApiRequestCoroutineWithoutTokenUrl<T>(string url, ApiRequestOptions options, TaskCompletionSource<PlaySafeApiResponse<T>> tcs, System.Type responseType)
        {
            UnityWebRequest www = null;
            // Also run if Unity stops this coroutine: a throw, a deactivated GameObject or a destroyed one must not leave the awaited task pending.
            Action finish = () =>
            {
                tcs.TrySetResult(new PlaySafeApiResponse<T> { Success = false, ErrorMessage = "Request failed." });
                www?.Dispose();
            };
            _inFlightRequests.Add(finish);

            try
            {
                // Create request based on method
                if (options.Method.ToUpper() == "GET")
                {
                    www = UnityWebRequest.Get(url);
                }
                else if (options.Method.ToUpper() == "POST" && options.Form != null)
                {
                    www = UnityWebRequest.Post(url, options.Form);
                }
                else if (options.Method.ToUpper() == "POST")
                {
                    www = new UnityWebRequest(url, "POST");
                    www.downloadHandler = new DownloadHandlerBuffer();

                    if (options.RequestBody != null)
                    {
                        string json = JsonConvert.SerializeObject(options.RequestBody);
                        byte[] jsonToSend = new System.Text.UTF8Encoding().GetBytes(json);
                        www.uploadHandler = new UploadHandlerRaw(jsonToSend);
                        www.SetRequestHeader("Content-Type", "application/json");
                    }
                }
                else
                {
                    tcs.SetResult(new PlaySafeApiResponse<T>
                    {
                        Success = false,
                        ErrorMessage = $"Unsupported HTTP method: {options.Method}",
                        Data = default(T)
                    });
                    yield break;
                }

                // Set authorization header
                SetAuthHeaders(www);

                if (options.TimeoutSeconds > 0)
                {
                    www.timeout = options.TimeoutSeconds;
                }

                // Send request
                yield return www.SendWebRequest();
                NoteRefusedPlayerToken(www);

                // Handle response
                var response = new PlaySafeApiResponse<T>
                {
                    RawResponse = www.downloadHandler.text,
                    Success = www.result == UnityWebRequest.Result.Success,
                    StatusCode = www.responseCode,
                    RetryAfter = www.GetResponseHeader("Retry-After")
                };

                if (!response.Success)
                {
                    response.ErrorMessage = www.error;
                    LogError($"{options.Method} request error: {www.error}");
                    Log(www.downloadHandler.text);
                }
                else
                {
                    try
                    {
                        if (!string.IsNullOrEmpty(options.SuccessMessage))
                        {
                            Log(options.SuccessMessage);
                        }
                        if (options.LogResponseBody)
                        {
                            Log(www.downloadHandler.text);
                        }

                        // Parse response if we have a specific type
                        if (responseType != typeof(object) && responseType != typeof(string) && !string.IsNullOrEmpty(www.downloadHandler.text))
                        {
                            response.Data = JsonConvert.DeserializeObject<T>(www.downloadHandler.text);
                        }
                        else if (responseType == typeof(string))
                        {
                            response.Data = (T)(object)www.downloadHandler.text;
                        }
                    }
                    catch (Exception ex)
                    {
                        response.Success = false;
                        response.ErrorMessage = "Could not parse response.";
                        LogError("Could not parse response.");
                        LogException(ex);
                    }
                }

                tcs.SetResult(response);
            }
            finally
            {
                _inFlightRequests.Remove(finish);
                finish();
            }
        }

        #endregion

        #region Web API Calls

        private IEnumerator GetProductAIConfig()
        {
            string url = AddTokenToUrl(PlaysafeBaseURL + "/remote-config?playerUserId=" + GetTelemetry().UserId);
            using (UnityWebRequest www = UnityWebRequest.Get(url))
            {
                SetAuthHeaders(www);
                yield return www.SendWebRequest();
                NoteRefusedPlayerToken(www);

                if (www.result != UnityWebRequest.Result.Success)
                {
                    LogError(www.error);
                    Log(www.downloadHandler.text);
                }
                else
                {
                    ProcessRemoteConfig(www.downloadHandler.text);
                }
            }
        }

        private void ProcessRemoteConfig(string jsonResponse)
        {
            try
            {
                RemoteConfigVoiceAIResponse response = JsonConvert.DeserializeObject<RemoteConfigVoiceAIResponse>(jsonResponse);
                if (response.Ok)
                {
                    RemoteConfigVoiceAIData config = response.Data;
                    float samplingRate = Mathf.Clamp(config.SamplingRate, 0f, 1f);

                    _recordingIntermissionSeconds = samplingRate > 0.000001f
                    ? Mathf.Max(0, (int)((RecordingDurationSeconds / samplingRate) - RecordingDurationSeconds))
                    : int.MaxValue;
                    
                    Debug.Log(response.Data);
                    _playerSessionIntervalInSeconds = config.SessionPulseIntervalSeconds;
                    
                    _silenceThreshold = config.AudioSilenceThreshold;
                    Log($"Silence Threshold: {_silenceThreshold}");
                }
                else
                {
                    Log($"PlaySafeManager: Remote config failed: {response.Message}");
                }
            }
            catch (Exception e)
            {
                LogError("PlaySafeManager: Could not parse remote config response."); 
                LogException(e);
            }
        }
        
        /// <summary>
        /// Gets the currently active poll for the product.
        /// </summary>
        public async Task<ActiveSenseiPollResponse?> GetActivePollAsync(string personaId)
        {
            string url = $"{PlaysafeBaseURL}/sensei/personas/{personaId}/polls/active/single";

            var response = await SendApiRequest<ActiveSenseiPollResponse>(url, new ApiRequestOptions
            {
                Method = "GET",
                SuccessMessage = "Active poll retrieved successfully"
            });

            return response.Success ? response.Data : null;
        }

        /// <summary>
        /// Casts a vote for a specific poll.
        /// </summary>
        /// <param name="pollId">The ID of the poll to vote on</param>
        /// <param name="response">The user's response/vote</param>
        public async Task<SenseiPollCastVoteResponse?> CastVoteAsync(string pollId, string response)
        {
            string url = $"{PlaysafeBaseURL}/sensei/polls/{pollId}/votes";
            string playerUserId = GetTelemetry().UserId;

            var requestBody = new
            {
                userId = playerUserId,
                response = response
            };

            var apiResponse = await SendApiRequest<SenseiPollCastVoteResponse>(url, new ApiRequestOptions
            {
                Method = "POST",
                RequestBody = requestBody,
                SuccessMessage = "Vote cast successfully"
            });

            return apiResponse.Success ? apiResponse.Data : null;
        }

        /// <summary>
        /// Gets the voting results for a specific poll.
        /// </summary>
        /// <param name="pollId">The ID of the poll to get results for</param>
        public async Task<SenseiPollVoteResultsResponse?> GetPollResultsAsync(string pollId)
        {
            string url = $"{PlaysafeBaseURL}/sensei/polls/{pollId}/results";

            var response = await SendApiRequest<SenseiPollVoteResultsResponse>(url, new ApiRequestOptions
            {
                Method = "GET",
                SuccessMessage = "Poll results retrieved successfully"
            });

            return response.Success ? response.Data : null;
        }
       
        /// <summary>
        /// Gets the voting results for a specific poll.
        /// </summary>
        /// <param name="pollId">The ID of the poll to get results for</param>
        public async Task<SenseiPlayerPollVotesResponse?> GetPlayerPollVotesAsync(string pollId)
        {
            string playerUserId = GetTelemetry().UserId;
            string url = $"{PlaysafeBaseURL}/sensei/polls/{pollId}/votes/player?userId={playerUserId}";

            var response = await SendApiRequest<SenseiPlayerPollVotesResponse>(url, new ApiRequestOptions
            {
                Method = "GET",
                SuccessMessage = "Player poll votes retrieved successfully"
            });

            return response.Success ? response.Data : null;
        }
                      
        /// <summary>
        /// Gets the current status of a player including any active violations.
        /// </summary>
        public async Task<PlayerStatusResponse?> GetPlayerStatusAsync()
        {
            string playerUserId = GetTelemetry().UserId;
            if (string.IsNullOrEmpty(playerUserId))
            {
                LogError("GetPlayerStatusAsync: No user ID found");
                return null;
            }

            string url = $"{PlaysafeBaseURL}/player/status?userId={playerUserId}";

            var response = await SendApiRequest<PlayerStatusResponse>(url, new ApiRequestOptions
            {
                Method = "GET",
                SuccessMessage = "Player status retrieved successfully"
            });

            return response.Success ? response.Data : null;
        }

         /// <summary>
        /// Appeals a player ban.
        /// </summary>
        public async Task<BanAppealResponse?> AppealBanAsync(string appealReason)
        {
            string url = $"{PlaysafeBaseURL}/ban-appeals";
            string playerUsername = GetTelemetry().UserName;

            var requestBody = new
            {
                playerUsername,
                appealReason = !string.IsNullOrEmpty(appealReason) ? appealReason : null,
                source = ModerationSource.UNITY_SDK.Value,
                platform = ModerationPlatform.IN_GAME.Value
            };

            var response = await SendApiRequest<BanAppealResponse>(url, new ApiRequestOptions
            {
                Method = "POST",
                RequestBody = requestBody,
                SuccessMessage = "Ban appeal successful"
            });

            return response.Success ? response.Data : null;
        }

        /// <summary>
        /// Gets the list of available product actions that can be taken against players.
        /// This method is only available to dev players.
        /// </summary>
        public async Task<ProductActionsResponse> GetProductActionsAsync()
        {
             string url = $"{PlaysafeBaseURL}/product-actions";

            var response = await SendApiRequest<ProductActionsResponse>(url, new ApiRequestOptions
            {
                Method = "GET",
                SuccessMessage = "Product actions retrieved successfully"
            });

            return response.Success ? response.Data : null;
        }

        /// <summary>
        /// Manually applies a moderation action on a player.
        /// Use <see cref="GetProductActionsAsync"/> to retrieve available actions first.
        /// This method is only available to dev players.
        /// </summary>
        /// <param name="playerUserId">The target player's user ID (required)</param>
        /// <param name="productActionId">The product action ID to apply (required)</param>
        /// <param name="durationInMinutes">Duration of the action in minutes (required)</param>
        /// <param name="playerUsername">The target player's username (required)</param>
        /// <param name="numberOfStrikes">Number of strikes to apply (optional, default 1)</param>
        /// <param name="description">Description of why the action is being taken (optional)</param>
        public async Task<ManualActionResponse> TakeManualActionOnPlayerAsync(
            string playerUserId,
            string productActionId,
            int durationInMinutes,
            string playerUsername,
            int numberOfStrikes = 1,
            string description = null,
            int timeoutSeconds = 15)
        {
            string url = $"{PlaysafeBaseURL}{VoiceModerationEndpoint}/manual-action/player";

            AudioEventRequestData telemetry = GetTelemetry();

            var requestBody = new
            {
                playerUserId,
                playerUsername,
                productActionId,
                durationInMinutes,
                numberOfStrikes,
                description,
                actionByPlayerUserId = telemetry.UserId,
                actionByPlayerUsername = telemetry.UserName,
                source = ModerationSource.UNITY_SDK.Value,
                platform = ModerationPlatform.IN_GAME.Value
            };

            var response = await SendApiRequest<ManualActionResponse>(url, new ApiRequestOptions
            {
                Method = "POST",
                RequestBody = requestBody,
                SuccessMessage = "Manual action applied successfully",
                TimeoutSeconds = timeoutSeconds
            });

            return response.Success ? response.Data : null;
        }

        /// <summary>
        /// Forgives a player, clearing their active action log and optionally resetting their strikes.
        /// This method is only available to dev players.
        /// </summary>
        /// <param name="playerUserId">The target player's user ID (required)</param>
        /// <param name="shouldResetStrikes">Whether to reset the player's strike count (optional, default false)</param>
        public async Task<ForgivePlayerResponse> ForgivePlayerAsync(
            string playerUserId,
            bool shouldResetStrikes = false)
        {
            if (!_isPlayerDev)
            {
                LogWarning("ForgivePlayerAsync: Only dev players can forgive players.");
                return null;
            }

            string url = $"{PlaysafeBaseURL}{VoiceModerationEndpoint}/forgive";

            AudioEventRequestData telemetry = GetTelemetry();

            var requestBody = new
            {
                playerUserId,
                shouldResetStrikes,
                actionByPlayerUserId = telemetry.UserId,
                actionByPlayerUsername = telemetry.UserName
            };

            var response = await SendApiRequest<ForgivePlayerResponse>(url, new ApiRequestOptions
            {
                Method = "POST",
                RequestBody = requestBody,
                SuccessMessage = "Player forgiven successfully"
            });

            return response.Success ? response.Data : null;
        }

        /// <summary>
        /// Estimates whether the speaker in a clip sounds like a child or an adult.
        /// This is an estimate, not age verification: use it to add protections, never on its own
        /// to grant access or to remove them. Call it from the main thread.
        /// This behaves as default <see cref="SpeakerAgeOptions"/>, so the conclusion can be
        /// <see cref="SpeakerAgeConclusion.PossibleMinor"/>. Pass <c>new SpeakerAgeOptions { MinorSensitive = false }</c>
        /// to the overload with options for the three-value result.
        /// </summary>
        /// <param name="samples">PCM samples from -1 to 1, interleaved when there is more than one channel.
        /// Send at least 8 seconds of the player speaking alone; 120 seconds is the limit. A long clip is copied
        /// and encoded before it is sent, so a two minute clip briefly needs about 90 MB at 48 kHz stereo.</param>
        /// <param name="sampleRate">Sample rate of <paramref name="samples"/>, from 8000 to 48000.</param>
        /// <param name="channels">Number of channels in <paramref name="samples"/>, from 1 to 8.</param>
        /// <returns>The estimate (its Data is never null), or null when the clip was refused or the request failed (the reason is logged).</returns>
        [ItemCanBeNull]
        public Task<SpeakerAgeResponse> EstimateSpeakerAgeAsync(float[] samples, int sampleRate, int channels = 1)
            => EstimateSpeakerAgeAsync(samples, sampleRate, channels, null);

        /// <summary>
        /// Same as the overload without options, with a choice of which speaker to estimate
        /// (<see cref="SpeakerAgeOptions.Mode"/>) and whether to report a low-confidence possible_minor
        /// conclusion (<see cref="SpeakerAgeOptions.MinorSensitive"/>). Treat possible_minor as a prompt
        /// for extra care, not a finding.
        /// </summary>
        /// <param name="samples">See the overload without options.</param>
        /// <param name="sampleRate">See the overload without options.</param>
        /// <param name="channels">See the overload without options.</param>
        /// <param name="options">Estimate settings. Null means the defaults.</param>
        /// <returns>The estimate (its Data is never null), or null when the clip was refused or the request failed (the reason is logged).</returns>
        [ItemCanBeNull]
        public async Task<SpeakerAgeResponse> EstimateSpeakerAgeAsync(float[] samples, int sampleRate, int channels, SpeakerAgeOptions options)
        {
            string problem = PlaySafeSpeakerAgeClip.Validate(samples, sampleRate, channels);
            if (problem != null)
            {
                LogError($"EstimateSpeakerAgeAsync: {problem}");
                return null;
            }

            try
            {
                if (!CanStartRequest())
                    return null;

                // A game that retries on null must not encode and upload again while the service is refusing calls.
                float wait = _speakerAgeRetryAt - Time.realtimeSinceStartup;
                if (wait > 0f)
                {
                    LogWarning($"EstimateSpeakerAgeAsync: the service asked for a pause. Try again in {Mathf.CeilToInt(wait)} s.");
                    return null;
                }

                // The encode runs on a worker thread, so it gets its own copy: the caller may reuse the buffer.
                float[] clip = (float[])samples.Clone();
                byte[] opusBlob = await RunOffMainThread(() =>
                {
                    float[] mono = PlaySafeSpeakerAgeClip.ToEncoderInput(clip, sampleRate, channels, out int encodeRate);
                    return PlaySafeOpusEncoder.Encode(mono, mono.Length, encodeRate, PlaySafeOpusEncoder.VoiceAnalysis).blob;
                });

                WWWForm form = new WWWForm();
                form.AddBinaryData("opusChunks", opusBlob, "audio.opus", "application/octet-stream");
                foreach (var field in PlaySafeSpeakerAgeClip.OptionFields(options))
                    form.AddField(field.Key, field.Value);

                var response = await SendApiRequest<SpeakerAgeResponse>(PlaysafeBaseURL + SpeakerAgeOpusEndpoint, new ApiRequestOptions
                {
                    Method = "POST",
                    Form = form,
                    LogResponseBody = false,
                    // The service answers within 9 s; the rest is the upload of a long clip on a slow connection.
                    TimeoutSeconds = SpeakerAgeRequestTimeoutSeconds
                });

                if (!response.Success)
                {
                    float pause = PlaySafeSpeakerAgeClip.RetryDelaySeconds(response.StatusCode, response.RetryAfter);
                    if (pause > 0f)
                        _speakerAgeRetryAt = Time.realtimeSinceStartup + pause;
                    return null;
                }

                if (response.Data?.Data == null)
                {
                    LogError("EstimateSpeakerAgeAsync: the response held no estimate.");
                    return null;
                }

                return response.Data;
            }
            catch (Exception e)
            {
                LogError("EstimateSpeakerAgeAsync failed.");
                LogException(e);
                return null;
            }
        }

        #endregion

        #region Dev status
        private async Task<PlayerIsDevResponse> GetIsPlayerDevAsync()
        {
            // Default to non-dev unless the API tells us otherwise.
            bool isDev = false;

            if (GetTelemetry == null)
            {
                LogWarning("GetIsPlayerDevAsync: GetTelemetry is not set; assuming non-dev.");
                _isPlayerDev = false;
                return null;
            }

            string playerUserId = GetTelemetry().UserId;
            if (string.IsNullOrEmpty(playerUserId))
            {
                LogWarning("GetIsPlayerDevAsync: No user ID found; assuming non-dev.");
                _isPlayerDev = false;
                return null;
            }

            if (string.IsNullOrEmpty(appKey))
            {
                LogWarning("GetIsPlayerDevAsync: appKey is not set; assuming non-dev.");
                _isPlayerDev = false;
                return null;
            }

            // Note: This endpoint returns { ok, data: { isDev }, message }.
            string url = $"{PlaysafeBaseURL}{DevBaseEndpoint}/player-is-dev?playerUserId={playerUserId}";

            var response = await SendApiRequest<PlayerIsDevResponse>(url, new ApiRequestOptions
            {
                Method = "GET"
            });

            if (response.Success)
            {
                var result = response.Data;
                if (result != null && result.Ok && result.Data != null)
                {
                    isDev = result.Data.IsDev;
                }
                else if (result != null && !result.Ok)
                {
                    LogWarning($"GetIsPlayerDev failed: {result.Message}");
                }
                else
                {
                    LogWarning("GetIsPlayerDev returned an unexpected response; assuming non-dev.");
                }

                _isPlayerDev = isDev;
                Log($"Player is dev: {_isPlayerDev}");
                return result;
            }
            else
            {
                LogError("Failed to get player dev status");
                _isPlayerDev = false;
                return null;
            }
        }

        private IEnumerator GetIsPlayerDevCoroutine()
        {
            if (_isFetchingPlayerDevStatus)
                yield break;

            _isFetchingPlayerDevStatus = true;

            var task = GetIsPlayerDevAsync();

            while (!task.IsCompleted)
                yield return null;

            _isFetchingPlayerDevStatus = false;

            if (task.IsFaulted)
                Debug.LogException(task.Exception);
        }

        #endregion Dev status

        #region Data Classes

        public class PlayerReportRequest
        {
            public string reporterPlayerUserId;
            public string targetPlayerUserId;
            public string source;
            public string platform;

            /// <summary>Optional reason for the moderation event; omitted from the payload when null.</summary>
            [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
            public string reason;
        }

        public class AudioEventRequestData
        {
            public string UserId;
            public string RoomId;
            public string UserName;
            public string Language;
            public ModerationSource Source;
            public ModerationPlatform Platform;
        }

        #endregion
        
        public enum PlaySafeLogLevel
        {
            None    = 0,   // nothing
            Exception   = 1,   // only Exceptions
            Error   = 2,   // only LogError & Exceptions
            Warning = 3,   // + LogWarning
            Info    = 4,   // + Log (regular)
            Verbose = 5    // + super-noisy traces
        }

        public PlaySafeLogLevel GetLogLevel()
        {
            return logLevel;
        }
        public PlaySafeLogLevel SetLogLevel(PlaySafeLogLevel newLogLevel)
        {
            return logLevel = newLogLevel;
        }
        
        
        private void LogError(string msg)
        {
            Log(msg, PlaySafeLogLevel.Error);
        }
        
        private void LogWarning(string msg)
        {
            Log(msg, PlaySafeLogLevel.Warning);
        }
        
        private void LogException(Exception e)
        {
            Log(e.ToString(), PlaySafeLogLevel.Exception);
        }
        
        private void Log(string msg, PlaySafeLogLevel lvl = PlaySafeLogLevel.Info)
        {
            if (lvl > logLevel || logLevel == PlaySafeLogLevel.None) return;

            switch (lvl)
            {
                case PlaySafeLogLevel.Exception:   Debug.LogError(msg);   break;
                case PlaySafeLogLevel.Error:   Debug.LogError(msg);   break;
                case PlaySafeLogLevel.Warning: Debug.LogWarning(msg); break;
                default:                       Debug.Log(msg);        break;
            }
        }

        /// <summary>
        /// Proves to PlaySafe who the player is, with a short-lived token your own backend signs for its logged-in player.
        /// Call and await this before <see cref="Initialize"/>, and again whenever a different player signs in.
        /// </summary>
        /// <param name="fetchToken">Asks your backend for a token. PlaySafe calls it now, and again before each token expires.</param>
        /// <returns>True when the first token arrived. On false, PlaySafe keeps trying in the background.</returns>
        public async Task<bool> SetPlayerTokenProviderAsync(Func<Task<string>> fetchToken)
        {
            if (fetchToken == null)
                throw new ArgumentNullException(nameof(fetchToken));

            _playerToken.Clear();
            _playerTokenProvider = fetchToken;
            return await FetchPlayerTokenAsync();
        }

        /// <summary>Forgets the player's token, for example when the player signs out.</summary>
        public void ClearPlayerToken()
        {
            _playerTokenProvider = null;
            _playerToken.Clear();
        }

        private void RefreshPlayerTokenIfDue()
        {
            if (_playerTokenProvider != null && _playerToken.ShouldFetch(Time.realtimeSinceStartupAsDouble))
                _ = FetchPlayerTokenAsync();
        }

        private async Task<bool> FetchPlayerTokenAsync()
        {
            int generation = _playerToken.BeginFetch();
            string token = null;
            try
            {
                token = await _playerTokenProvider();
            }
            catch (Exception e)
            {
                LogException(e);
            }

            bool isStored = _playerToken.CompleteFetch(generation, token, Time.realtimeSinceStartupAsDouble, DateTimeOffset.UtcNow);
            if (!isStored)
                LogError("PlaySafeManager: No usable player token from the game's backend.");
            return isStored;
        }

        /// <summary>
        /// Gets a token from your product's auth URL. It does not prove who the player is, because the player ID comes
        /// from this device. Use <see cref="SetPlayerTokenProviderAsync"/> for that.
        /// </summary>
        public async Task<PlayerAuthTokenResponse?> SetCustomAuth()
        {
            // Note: We don't use AddTokenToUrl here since we're getting the token in the first place
            string url = $"{PlaysafeBaseURL}/auth-urls/player-auth-token";
            string playerUserId = GetTelemetry().UserId;

            var requestBody = new
            {
                playerUserId
            };

            if (!CanStartRequest())
                return null;

            // Special case: don't add token to URL since we're getting the token
            var tcs = new TaskCompletionSource<PlaySafeApiResponse<PlayerAuthTokenResponse>>();
            var options = new ApiRequestOptions
            {
                Method = "POST",
                RequestBody = requestBody,
                // The response is the player's auth token.
                LogResponseBody = false,
                SuccessMessage = "SetCustomAuth completed"
            };
            StartCoroutine(SendApiRequestCoroutineWithoutTokenUrl(url, options, tcs, typeof(PlayerAuthTokenResponse)));
            var response = await tcs.Task;

            if (response.Success && response.Data != null)
            {
                var result = response.Data;

                if (result.Ok && result.Data != null)
                {
                    _hasCustomAuth = true;
                    _authToken = result.Data.Token;
                    Log("Custom auth token retrieved successfully");
                }

                return result;
            }
            else
            {
                LogError("Error! Failed to setup custom auth.");
                return null;
            }
        }
    }
}
