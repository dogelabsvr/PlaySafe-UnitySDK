#nullable enable
using System;
using Newtonsoft.Json;
using System.Collections.Generic;

namespace _DL.PlaySafe  
{ 
    public class PlaySafeApiResponse : PlaySafeApiResponse<object> {}
    
    public class PlaySafeApiResponse<T>
    {
        [JsonProperty("ok")]
        public bool Ok { get; set; }
        
        [JsonProperty("data")]
        public T? Data { get; set; }
        
        [JsonProperty("message")]
        public string Message { get; set; }
    }

    public class PlaySafeActionResponse : PlaySafeApiResponse<DataRecommendation> {}
    

    public class DataRecommendation
    {
        // The recommendation data
        [JsonProperty("recommendation")]
        public Recommendation Recommendation { get; set; }
        
        // Server time
        [JsonProperty("serverTime")]
        public string ServerTime { get; set; }

        [JsonProperty("transcript")]
        public string Transcript { get; set; }

        [JsonProperty("hasSpeech")]
        public bool HasSpeech { get; set; }

        [JsonProperty("confidence")]
        public double? Confidence { get; set; }
    }

    public class Recommendation
    {
        // The name of the policy
        [JsonProperty("policyName")]
        public string PolicyName { get; set; }

        // Indicates whether there was a violation
        [JsonProperty("hasViolation")]
        public bool HasViolation { get; set; }

        // A list of actions to be taken
        [JsonProperty("actions")]
        public List<ActionItem> Actions { get; set; }
    }

    //#region Player Status
    public class PlayerStatusResponse : PlaySafeApiResponse<PlayerStatusData> {}

    public class PlayerStatusData
    {
        [JsonProperty("hasViolation")]
        public bool HasViolation { get; set; }
        
        [JsonProperty("activeActionLog")]
        public ActionLog ActiveActionLog { get; set; }
        
        [JsonProperty("serverTime")]
        public DateTime ServerTime { get; set; }
    }

    public class ActionLog
    {
        [JsonProperty("id")]
        public string Id { get; set; }

        [JsonProperty("actionFriendlyName")]
        public string ActionFriendlyName { get; set; }

        [JsonProperty("triggersStrike")]
        public bool TriggersStrike { get; set; }

        [JsonProperty("actionValue")]
        public string ActionValue { get; set; }

        [JsonProperty("violationType")]
        public string ViolationType { get; set; }

        [JsonProperty("trigger")]
        public string Trigger { get; set; }

        [JsonProperty("description")]
        public string Description { get; set; }

        [JsonProperty("transcript")]
        public string Transcript { get; set; }

        [JsonProperty("isActive")]
        public bool IsActive { get; set; }

        [JsonProperty("durationInMinutes")]
        public int DurationInMinutes { get; set; }

        [JsonProperty("delayInSeconds")]
        public int DelayInSeconds { get; set; }

        [JsonProperty("endDate")]
        public DateTime EndDate { get; set; }

        [JsonProperty("createdAt")]
        public DateTime CreatedAt { get; set; }

        [JsonProperty("updatedAt")]
        public DateTime UpdatedAt { get; set; }
    }
    //#endregion

    public class ActionItem
    {
        [JsonProperty("action")]
        public string Action { get; set; }

        [JsonProperty("durationInMinutes")]
        public int DurationInMinutes { get; set; }

        [JsonProperty("actionEndDate")]
        public DateTime ActionEndDate { get; set; }

        [JsonProperty("violationType")]
        public string ViolationType { get; set; }

        [JsonProperty("reason")]
        public string Reason { get; set; }
    }
    
    public class RemoteConfigVoiceAIResponse: PlaySafeApiResponse<RemoteConfigVoiceAIData>{}

    public class RemoteConfigVoiceAIData
    {
        [JsonProperty("samplingRate")]
        public float SamplingRate { get; set; }

        [JsonProperty("isSmartSamplingEnabled")]
        public bool IsSmartSamplingEnabled { get; set;}

        [JsonProperty("audioSilenceThreshold")]
        public float AudioSilenceThreshold { get; set;}

        [JsonProperty("playerStatsExpiryInDays")]
        public int PlayerStatsExpiryInDays { get; set; }
        
        [JsonProperty("sessionPulseIntervalSeconds")]
        public int SessionPulseIntervalSeconds { get; set; }
    }

    //
    public class SenseiPollVoteResponse {
        [JsonProperty("value")]
        public string Value { get; set; }
    }

    public class SenseiPollCastVoteData {
        [JsonProperty("id")]
        public string Id { get; set; }

        [JsonProperty("pollId")] 
        public string PollId { get; set; }

        [JsonProperty("playerUserId")]
        public string UserId { get; set; }

        [JsonProperty("response")]
        public SenseiPollVoteResponse Response { get; set; }

        [JsonProperty("createdAt")]
        public DateTime CreatedAt { get; set; }

        [JsonProperty("updatedAt")]
        public DateTime UpdatedAt { get; set; }
    } 

    public class SenseiPollCastVoteResponse : PlaySafeApiResponse<SenseiPollCastVoteData> {}

    public class ActiveSenseiPollData {
        [JsonProperty("id")]
        public string Id { get; set; }

        [JsonProperty("question")] 
        public string Question { get; set; }   
        
        [JsonProperty("assetUrl")] 
        public string AssetUrl { get; set; }        
        
        [JsonProperty("assetType")] 
        public string AssetType { get; set; }

        [JsonProperty("options")]
        public List<string> Options { get; set; }

        [JsonProperty("expiresAt")]
        public string ExpiresAt { get; set; }

        [JsonProperty("personaId")]
        public string PersonaId { get; set; }

        [JsonProperty("productId")]
        public string ProductId { get; set; }

        [JsonProperty("isActive")]
        public bool IsActive { get; set; }
    }

    public class ActiveSenseiPollResponse: PlaySafeApiResponse<ActiveSenseiPollData> {}

    public class SenseiPollVoteResultsData {
        [JsonProperty("votes")]
        public int Votes { get; set; }

        [JsonProperty("breakdown")]
        public Dictionary<string, int> Breakdown { get; set; }
    }

    public class SenseiPollVoteResultsResponse: PlaySafeApiResponse<SenseiPollVoteResultsData> {}

    public class SenseiPlayerPollVote
    {
        [JsonProperty("id")]
        public string Id { get; set; }

        [JsonProperty("pollId")]
        public string PollId { get; set; }

        [JsonProperty("playerUserId")]
        public string PlayerUserId { get; set; }

        [JsonProperty("hashedPlayerUsername")]
        public string HashedPlayerUsername { get; set; }

        [JsonProperty("response")]
        public SenseiPollVoteResponse Response { get; set; }

        [JsonProperty("createdAt")]
        public DateTime CreatedAt { get; set; }

        [JsonProperty("updatedAt")]
        public DateTime UpdatedAt { get; set; }
    }
    
    public class SenseiPlayerPollVotesResponse : PlaySafeApiResponse<List<SenseiPlayerPollVote>> {}

    //#region Ban Appeal
    public class BanAppealResponse: PlaySafeApiResponse<bool> {}
    //#endregion

    //#region Product Actions
    public class ProductActionData
    {
        [JsonProperty("id")]
        public string Id { get; set; }

        [JsonProperty("name")]
        public string Name { get; set; }

        [JsonProperty("description")]
        public string Description { get; set; }

        [JsonProperty("value")]
        public string Value { get; set; }

        [JsonProperty("isPermanent")]
        public bool IsPermanent { get; set; }

        [JsonProperty("createdAt")]
        public DateTime CreatedAt { get; set; }

        [JsonProperty("updatedAt")]
        public DateTime UpdatedAt { get; set; }
    }

    public class ProductActionsResponse : PlaySafeApiResponse<List<ProductActionData>> {}
    //#endregion

    //#region Manual Action
    public class ManualActionResponse : PlaySafeApiResponse<ActionLog> {}
    //#endregion

    //#region Forgive Player
    public class ForgivePlayerResponse : PlaySafeApiResponse<object> {}
    //#endregion

    //#region Moderation events
    public class ModerationEvent
    {
        [JsonProperty("id")]
        public string Id { get; set; }

        [JsonProperty("productId")]
        public string ProductId { get; set; }

        [JsonProperty("reporterPlayerUserId")]
        public string ReporterPlayerUserId { get; set; }

        [JsonProperty("reporterRole")]
        public string ReporterRole { get; set; }

        [JsonProperty("targetPlayerUserId")]
        public string TargetPlayerUserId { get; set; }

        [JsonProperty("eventType")]
        public string EventType { get; set; }

        [JsonProperty("createdAt")]
        public DateTime CreatedAt { get; set; }

        [JsonProperty("updatedAt")]
        public DateTime UpdatedAt { get; set; }
    }

    public class ModerationEventResponse : PlaySafeApiResponse<ModerationEvent>  {}

    //#endregion

    #region Speaker age
    public class SpeakerAgeResponse : PlaySafeApiResponse<SpeakerAgeData> {}

    public class SpeakerAgeData
    {
        private string _conclusion = SpeakerAgeConclusion.Uncertain;
        private string _tier;

        /// <summary>How likely the speaker is a child, from 0 to 1. Null when no estimate could be made.</summary>
        [JsonProperty("isChildProbability")]
        public float? IsChildProbability { get; set; }

        /// <summary>
        /// One of the <see cref="SpeakerAgeConclusion"/> values. A value this SDK does not know, or none, reads as
        /// <see cref="SpeakerAgeConclusion.Uncertain"/>.
        /// </summary>
        [JsonProperty("conclusion")]
        public string Conclusion
        {
            get => _conclusion;
            set => _conclusion = SpeakerAgeConclusion.Normalize(value);
        }

        /// <summary>Why the estimate was or was not made: one of the <see cref="SpeakerAgeReason"/> values.</summary>
        [JsonProperty("reason")]
        public string Reason { get; set; }

        /// <summary>How sure the service is of a likely_child or possible_minor conclusion. None for any other conclusion.</summary>
        [JsonIgnore]
        public SpeakerAgeTier Tier => SpeakerAgeTierParser.Parse(_tier);

        /// <summary>The tier string as the service sent it. Prefer <see cref="Tier"/>.</summary>
        [JsonProperty("tier")]
        public string TierValue
        {
            get => _tier;
            set => _tier = value;
        }

        /// <summary>
        /// How many speakers were scored in <see cref="SpeakerAgeMode.Youngest"/> mode. 0 in any other mode.
        /// </summary>
        [JsonProperty("speakersScored")]
        public int SpeakersScored { get; set; }
    }

    /// <summary>Which speaker the estimate is about.</summary>
    public enum SpeakerAgeMode
    {
        /// <summary>The headset wearer: the near speaker with the most speech. This is the default.</summary>
        Wearer,
        /// <summary>When several near speakers are heard, the one who sounds youngest.</summary>
        Youngest
    }

    /// <summary>How sure the service is of a likely_child or possible_minor conclusion.</summary>
    public enum SpeakerAgeTier
    {
        None,
        Low,
        Medium,
        High
    }

    /// <summary>Optional settings for an age estimate. The defaults give the same request as the overload without options.</summary>
    public class SpeakerAgeOptions
    {
        /// <summary>Which speaker to estimate. Defaults to <see cref="SpeakerAgeMode.Wearer"/>.</summary>
        public SpeakerAgeMode Mode { get; set; } = SpeakerAgeMode.Wearer;

        /// <summary>
        /// When true, speakers near the child and adult boundary can come back as
        /// <see cref="SpeakerAgeConclusion.PossibleMinor"/> instead of adult or uncertain. Defaults to true.
        /// Set it to false for the three-value result (likely_child, likely_adult, uncertain).
        /// </summary>
        public bool MinorSensitive { get; set; } = true;
    }

    internal static class SpeakerAgeTierParser
    {
        internal static SpeakerAgeTier Parse(string value)
        {
            switch (value)
            {
                case "high":   return SpeakerAgeTier.High;
                case "medium": return SpeakerAgeTier.Medium;
                case "low":    return SpeakerAgeTier.Low;
                default:       return SpeakerAgeTier.None;
            }
        }
    }

    public static class SpeakerAgeConclusion
    {
        public const string LikelyChild   = "likely_child";
        public const string LikelyAdult   = "likely_adult";
        public const string Uncertain     = "uncertain";
        /// <summary>Only returned when <see cref="SpeakerAgeOptions.MinorSensitive"/> is true (the default).</summary>
        public const string PossibleMinor = "possible_minor";

        /// <summary>Returns <paramref name="value"/> when it is a known conclusion, otherwise <see cref="Uncertain"/>.</summary>
        public static string Normalize(string value)
        {
            switch (value)
            {
                case LikelyChild:
                case LikelyAdult:
                case PossibleMinor:
                    return value;
                default:
                    return Uncertain;
            }
        }
    }

    public static class SpeakerAgeReason
    {
        public const string Ok              = "ok";
        public const string NotEnoughSpeech = "not_enough_speech";
        public const string NoSpeech        = "no_speech";
        public const string NoNearSpeaker   = "no_near_speaker";
        public const string ClippedAudio    = "clipped_audio";
    }
    #endregion

    #region Dev status
    public class PlayerIsDevResponse : PlaySafeApiResponse<PlayerIsDevData> {}

    public class PlayerIsDevData
    {
        [JsonProperty("isDev")]
        public bool IsDev { get; set; }
    }
    #endregion

    #region Custom Auth
    public class PlayerAuthTokenResponse : PlaySafeApiResponse<PlayerAuthTokenData> {}

    public class PlayerAuthTokenData {
        [JsonProperty("token")]
        public string Token { get; set; }
    }
    #endregion

    #region Moderation Platform and Source
    public class ModerationPlatform
    {
        public static readonly ModerationPlatform IN_GAME   = new("in-game");
        public string Value { get; }
        private ModerationPlatform(string value) => Value = value;
    }

    public class ModerationSource
    {
        public static readonly ModerationSource UNITY_SDK   = new("unity-sdk");
        public string Value { get; }
        private ModerationSource(string value) => Value = value;
    }

    public static class ModerationEventType
    {
        public const string Report = "report";
        public const string Mute   = "mute";
        public const string Block  = "block";
    }
    #endregion 
}