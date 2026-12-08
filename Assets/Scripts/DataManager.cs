using UnityEngine;
using System.Collections.Generic;
using Supabase;
using Supabase.Gotrue.Exceptions;
using System;
using System.Threading.Tasks;
using System.IO;
using System.Linq;
using Epmr.Gameplay;
using FunctionsException = Supabase.Functions.Exceptions.FunctionsException;

public class DataManager : MonoBehaviour
{
    private static readonly string SUPABASE_URL =
        Environment.GetEnvironmentVariable("EPMR_SUPABASE_URL") ?? "http://127.0.0.1:54321";
    private static readonly string SUPABASE_PUBLISHABLE_KEY =
        Environment.GetEnvironmentVariable("EPMR_SUPABASE_PUBLISHABLE_KEY") ?? "sb_publishable_ACJWlzQHlZjBrEguHvfOxg_3BJgxAaH";
    private static SupabaseOptions options = new SupabaseOptions
    {
        AutoRefreshToken = true,
        AutoConnectRealtime = false // Email/password sign-in does not need realtime.
    };

    private static Client supabase = new Client(SUPABASE_URL, SUPABASE_PUBLISHABLE_KEY, options);
    private static Task initializationTask;

    public enum SignInResult
    {
        Success,
        InvalidCredentials,
        ServerError
    }

    public static DataManager Instance { get; private set; }
    public static string difficulty;
    public static float difficultySpeed;
    public static float userMaxPinchStrengthLbs;
    public static readonly List<Epmr.Gameplay.GameplaySession> Sessions =
        new List<Epmr.Gameplay.GameplaySession>();

    public static int currentSongId;
    public static string currentSongName;
    public static string currentSongArtist;
    public static long currentSongLengthMs;
    public static HashSet<int> playlistSongIds = null;
    public static string playlistSessionId;
    public static string playlistSessionStartedAt;
    public static int speedLevel = 0;
    public static int strengthLevel = 5;
    public static double targetForceLbs = 5;
    public const double PressThreshold = GameplaySession.PressThreshold;
    public const double ReleaseThreshold = GameplaySession.ReleaseThreshold;
    public static bool IsSignedIn => !string.IsNullOrEmpty(supabase.Auth.CurrentSession?.AccessToken)
        && supabase.Auth.CurrentUser != null;
    public static bool IsUploadingAnalytics { get; private set; }

    public static SessionRecord CreateSession(DateTime startedAtUtc)
    {
        return new SessionRecord {
            session_id = Guid.NewGuid().ToString(),
            user_id = supabase.Auth.CurrentUser?.Id,
            // supabase edge function will resolve the user's active composite playlist key, so no need to set it
            playlist_id = null,
            speed_level = speedLevel, strength_level = strengthLevel,
            unit = "lbs", target_force = targetForceLbs,
            datetime = startedAtUtc.ToUniversalTime().ToString("O"),
            created_at = startedAtUtc.ToUniversalTime().ToString("O")
        };
    }

    // Returns a user-facing error on failure; null means the batch was saved.
    public static async Task<string> UploadAnalytics()
    {
        if (IsUploadingAnalytics) return "An analytics upload is already in progress.";
        if (!IsSignedIn) return "Sign in to upload your session data.";  // the user shouldn't be able to reach this

        IsUploadingAnalytics = true;
        try
        {
            var batch = new List<GameplaySession>(Sessions);
            var songRuns = AnalyticsUpload.Prepare(batch, supabase.Auth.CurrentUser.Id);
            var first = songRuns[0];
            foreach (var run in songRuns.GetRange(1, songRuns.Count - 1)) {
                first.session.total_notes_spawned += run.session.total_notes_spawned;
                first.session.total_notes_pressed += run.session.total_notes_pressed;
                first.session.offnote_hits += run.session.offnote_hits;
                first.short_presses.AddRange(run.short_presses);
                first.long_presses.AddRange(run.long_presses);
            }
            first.session.client_session_id = playlistSessionId;
            first.session.datetime = playlistSessionStartedAt;
            songRuns = new List<AnalyticsSongRun> { first };
            var request = new Supabase.Functions.Client.InvokeFunctionOptions {
                Body = new Dictionary<string, object> { { "song_runs", songRuns } },
                Headers = new Dictionary<string, string> { { "apikey", SUPABASE_PUBLISHABLE_KEY } }
            };
            // Read the current token at shipping time; AutoRefreshToken maintains it.
            string receipt = await supabase.Functions.Invoke("upload-analytics",
                token: supabase.Auth.CurrentSession.AccessToken, options: request);

            if (!AnalyticsUpload.ReceiptMatches(receipt, songRuns))
                return "Upload could not be confirmed. Your song runs are still available. Select \"Finish Session\" again to retry.";

            // Only remove the uploaded snapshot, preserving any newer song runs.
            foreach (GameplaySession run in batch) Sessions.Remove(run);
            var profiles = await supabase.From<UserProfile>().Get();
            var profile = profiles.Models.Find(p => p.AuthUserId == supabase.Auth.CurrentUser.Id);
            if (profile != null) {
                speedLevel = profile.Speed; strengthLevel = profile.Strength; targetForceLbs = strengthLevel;
                difficulty = speedLevel <= 3 ? "Easy" : speedLevel <= 6 ? "Medium" : "Hard";
            }
            return null;
        }
        catch (ArgumentException exception)
        {
            return exception.Message;
        }
        catch (FunctionsException exception)
        {
            Debug.LogWarning($"Analytics upload failed (HTTP {exception.StatusCode}): {exception.Content}");
            if (exception.StatusCode == 401)
                return "Your sign-in expired. Sign in again before uploading.";
            if (exception.StatusCode == 409)
                return "Your profile needs exactly one active playlist before uploading.";
            return "Analytics could not be uploaded. Your song runs are still available. Select \"Finish Session\" again to retry.";
        }
        catch (Exception exception)
        {
            Debug.LogWarning($"Analytics upload failed ({exception.GetType().Name}).");
            return "Upload could not be confirmed. Your song runs are still available. Select \"Finish Session\" again to retry.";
        }
        finally
        {
            IsUploadingAnalytics = false;
        }
    }

    void Awake()
    {
        if (Instance != null && Instance != this)
        {
            Destroy(gameObject);
            return;
        }

        Instance = this;
        DontDestroyOnLoad(gameObject);
        difficultySpeed = 4f;
        userMaxPinchStrengthLbs = 0;
    }

    void OnDestroy()
    {
        if (Instance == this)
        {
            Instance = null;
        }
    }
    public static async Task<SignInResult> handleSignIn(string username, string password)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
            return SignInResult.InvalidCredentials;

        try
        {
            // Share initialization between attempts, but allow retry after a failure.
            if (initializationTask == null || initializationTask.IsFaulted || initializationTask.IsCanceled)
                initializationTask = supabase.InitializeAsync();

            await initializationTask;
            // Supabase's password sign-in expects an email address as the username.
            var session = await supabase.Auth.SignIn(username, password);
            if (session?.User != null) {
                var profile = await supabase.From<UserProfile>().Get();
                var user = profile.Models.Find(p => p.AuthUserId == session.User.Id);
                if (user == null) return SignInResult.ServerError;
                speedLevel = user.Speed; strengthLevel = user.Strength;
                targetForceLbs = strengthLevel;
                difficulty = speedLevel <= 3 ? "Easy" : speedLevel <= 6 ? "Medium" : "Hard";
                difficultySpeed = 4f;
            }
            return session?.User != null && !string.IsNullOrEmpty(session.AccessToken)
                ? SignInResult.Success
                : SignInResult.ServerError;
        }
        catch (GotrueException exception) when (
            exception.Reason == FailureHint.Reason.UserBadMultiple ||
            exception.Reason == FailureHint.Reason.UserBadPassword ||
            exception.Reason == FailureHint.Reason.UserBadLogin ||
            exception.Reason == FailureHint.Reason.UserBadEmailAddress ||
            exception.Reason == FailureHint.Reason.UserMissingInformation)
        {
            return SignInResult.InvalidCredentials;
        }
        catch (Exception)
        {
            return SignInResult.ServerError;
        }
    }

    [Supabase.Postgrest.Attributes.Table("User")]
    public class UserProfile : Supabase.Postgrest.Models.BaseModel {
        [Supabase.Postgrest.Attributes.Column("authUserID")] public string AuthUserId { get; set; }
        [Supabase.Postgrest.Attributes.Column("speed_level")] public int Speed { get; set; }
        [Supabase.Postgrest.Attributes.Column("strength_level")] public int Strength { get; set; }
    }
    [Supabase.Postgrest.Attributes.Table("Song")]
    public class SongRow : Supabase.Postgrest.Models.BaseModel
    {
        [Supabase.Postgrest.Attributes.Column("songID")] public int SongId { get; set; }
        [Supabase.Postgrest.Attributes.Column("name")] public string Name { get; set; }
        [Supabase.Postgrest.Attributes.Column("artist")] public string Artist { get; set; }
        [Supabase.Postgrest.Attributes.Column("notes_chart")] public string Chart { get; set; }
        [Supabase.Postgrest.Attributes.Column("song_ogg")] public string Audio { get; set; }
        [Supabase.Postgrest.Attributes.Column("length")] public long LengthMs { get; set; }
    }

    [Supabase.Postgrest.Attributes.Table("Playlist")]
    public class PlaylistRow : Supabase.Postgrest.Models.BaseModel
    {
        [Supabase.Postgrest.Attributes.Column("playlistID")] public int PlaylistId { get; set; }
        [Supabase.Postgrest.Attributes.Column("userID")] public int UserId { get; set; }
    }

    public static async Task<List<SongScanning.SongInfo>> LoadUserPlaylist(string cacheRoot)
    {
        if (!IsSignedIn) throw new InvalidOperationException("Sign in before loading your playlist.");
        var playlists = await supabase.From<PlaylistRow>()
            .Select("playlistID,userID")
            .Filter("is_active", Supabase.Postgrest.Constants.Operator.Equals, "true")
            .Get();
        if (playlists.Models.Count != 1)
            throw new InvalidOperationException("Please set one active playlist, then retry.");
        var playlist = playlists.Models[0];
        string downloadDirectory = Path.Combine(cacheRoot, playlist.UserId.ToString(), playlist.PlaylistId.ToString());
        // Filter both parts of the composite playlist key; RLS restricts access to this user.
        var response = await supabase.From<SongRow>()
            .Select("songID,name,artist,length,notes_chart,song_ogg,PlaylistSong!inner(playlistID,userID)")
            .Filter("PlaylistSong.playlistID", Supabase.Postgrest.Constants.Operator.Equals, playlist.PlaylistId.ToString())
            .Filter("PlaylistSong.userID", Supabase.Postgrest.Constants.Operator.Equals, playlist.UserId.ToString())
            .Get();
        var songs = response.Models;
        if (songs.Count == 0)
            throw new InvalidOperationException("Please set one active playlist, then retry.");
        if (songs.Any(song => string.IsNullOrWhiteSpace(song.Chart) || string.IsNullOrWhiteSpace(song.Audio)))
            throw new InvalidOperationException("A playlist song is missing its asset paths.");
        songs.Sort((left, right) => left.SongId.CompareTo(right.SongId));

        await CachePlaylist(songs, downloadDirectory);

        var found = new List<SongScanning.SongInfo>();
        foreach (var song in songs)
        {
            string directory = Path.Combine(downloadDirectory, song.SongId.ToString());
            string artist = song.Artist ?? string.Empty;
            found.Add(new SongScanning.SongInfo {
                songId = song.SongId,
                lengthMs = song.LengthMs,
                fileInfo = new FileInfo(Path.Combine(directory, "notes.chart")),
                playbackFileInfo = new FileInfo(Path.Combine(directory, "song.ogg")),
                name = song.Name,
                artist = artist,
                displayArtist = artist + " - " + song.Name,
                displayName = song.Name + " - " + artist
            });
        }
        return found;
    }

    private static async Task CachePlaylist(List<SongRow> songs, string directory)
    {
        string completionFile = Path.Combine(directory, ".complete");
        string manifest = string.Join("\n", songs.Select(song => $"{song.SongId}:{song.Chart}:{song.Audio}"));
        // Audio and chart files rarely change, so cached playlists are unlikely to go out of date
        bool cached = File.Exists(completionFile) && File.ReadAllText(completionFile) == manifest
            && songs.All(song => HasCachedFile(directory, song.SongId, "notes.chart")
                && HasCachedFile(directory, song.SongId, "song.ogg"));
        if (cached) return;

        if (Directory.Exists(directory)) Directory.Delete(directory, true);
        Directory.CreateDirectory(directory);
        try
        {
            var bucket = supabase.Storage.From("songs");
            foreach (var song in songs)
            {
                string songDirectory = Path.Combine(directory, song.SongId.ToString());
                Directory.CreateDirectory(songDirectory);
                byte[] chart = await bucket.Download(song.Chart, (EventHandler<float>)null);
                byte[] audio = await bucket.Download(song.Audio, (EventHandler<float>)null);
                if (chart.Length == 0 || audio.Length == 0)
                    throw new InvalidOperationException("A playlist song download was empty.");
                File.WriteAllBytes(Path.Combine(songDirectory, "notes.chart"), chart);
                File.WriteAllBytes(Path.Combine(songDirectory, "song.ogg"), audio);
            }
            // Publish the cache only after every chart and audio file has been saved.
            File.WriteAllText(completionFile, manifest);
        }
        catch
        {
            Directory.Delete(directory, true);
            throw;
        }
    }

    private static bool HasCachedFile(string directory, int songId, string filename)
    {
        var file = new FileInfo(Path.Combine(directory, songId.ToString(), filename));
        return file.Exists && file.Length > 0;
    }
}
