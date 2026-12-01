using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;
using UnityEngine.Networking;

[Serializable]
public class RecommendationCandidate
{
    public string code;
    public string displayName;
    public CampusBuildingCode building;
    public CampusPoiCategory category;
    public int floorNumber;
    public bool isPwdAccessible;
    public bool hasWorldPosition;
    public Vector3 worldPosition;
    public int targetIndex = -1;
}

[Serializable]
public class RecommendedPoi
{
    public string code;
    public string displayName;
    public string reason;
    public float score;
    public float distanceMeters = -1f;
    public CampusBuildingCode building;
    public CampusPoiCategory category;
    public bool isPwdAccessible;
    public bool fromBackend;
}

[Serializable]
public class VisitRecord
{
    public string roomCode;
    public string building;
    public string category;
    public int visitCount;
    public long lastVisitedUnix;
}

[Serializable]
public class UserRecommendationProfile
{
    public string userId;
    public List<string> preferredCategories = new List<string>();
    public List<VisitRecord> visits = new List<VisitRecord>();
}

[Serializable]
internal class BackendCandidateDto
{
    public string code;
    public string displayName;
    public string building;
    public string category;
    public int floorNumber;
    public bool isPwdAccessible;
    public bool hasWorldPosition;
    public float distanceMeters;
    public float floorDelta;
}

[Serializable]
internal class BackendRecommendRequest
{
    public string userId;
    public bool pwdMode;
    public string activeBuilding;
    public int maxResults;
    public List<string> preferredCategories = new List<string>();
    public List<VisitRecord> visits = new List<VisitRecord>();
    public List<BackendCandidateDto> candidates = new List<BackendCandidateDto>();
}

[Serializable]
internal class BackendRecommendedItemDto
{
    public string code;
    public string displayName;
    public string reason;
    public float score;
    public float distanceMeters;
}

[Serializable]
internal class BackendRecommendResponse
{
    public List<BackendRecommendedItemDto> items = new List<BackendRecommendedItemDto>();
}

[Serializable]
internal class BackendVisitRequest
{
    public string userId;
    public string roomCode;
    public string building;
    public string category;
    public long timestampUnix;
}

/// <summary>
/// Hybrid POI Recommendation System for AR Campus Guide.
/// Runs on-device scoring by default (indoor proximity, user interests/categories,
/// visit history/recency, and PWD accessibility mode) and optionally syncs with
/// an HTTP recommendation server when enableBackendSync is enabled.
/// </summary>
public class CampusRecommendationEngine : MonoBehaviour
{
    [Header("References")]
    [SerializeField] private DestinationManager destinationManager;
    [SerializeField] private PathVisualizer pathVisualizer;
    [SerializeField] private SpatialAnchorAligner aligner;

    [Header("Scoring Weights")]
    [SerializeField] private float weightProximity = 0.40f;
    [SerializeField] private float weightInterest = 0.28f;
    [SerializeField] private float weightHistory = 0.22f;
    [SerializeField] private float weightAccessibility = 0.10f;
    [SerializeField] private int maxRecommendations = 4;
    [SerializeField] private float proximityMaxMeters = 40f;

    [Header("Hybrid Backend Sync (Optional)")]
    [SerializeField] private bool enableBackendSync = false;
    [SerializeField] private string backendBaseUrl = "http://192.168.1.100:8080";
    [SerializeField] private float backendTimeoutSeconds = 2.5f;
    [SerializeField] private float minBackendRefreshInterval = 5f;

    private readonly List<RecommendedPoi> currentRecommendations = new List<RecommendedPoi>();
    private UserRecommendationProfile profile = new UserRecommendationProfile();
    private Coroutine activeBackendCoroutine;
    private float lastBackendFetchTime = -999f;
    private float lastAutoRefreshTime = -999f;
    private const float AutoRefreshCooldown = 1.0f;

    public IReadOnlyList<RecommendedPoi> CurrentRecommendations => currentRecommendations;
    public string LastSourceLabel { get; private set; } = "On-Device";

    public event Action<IReadOnlyList<RecommendedPoi>> RecommendationsUpdated;

    private string ProfileFilePath => Path.Combine(Application.persistentDataPath, "user_recommendation_profile.json");

    private void Awake()
    {
        AutoDiscoverReferences();
        LoadProfile();
    }

    private void OnEnable()
    {
        AutoDiscoverReferences();
        SubscribeEvents();
    }

    private void OnDisable()
    {
        UnsubscribeEvents();
    }

    public void AutoDiscoverReferences()
    {
        if (destinationManager == null)
            destinationManager = GetComponent<DestinationManager>() ?? FindAnyObjectByType<DestinationManager>();
        if (pathVisualizer == null)
            pathVisualizer = FindAnyObjectByType<PathVisualizer>();
        if (aligner == null)
            aligner = FindAnyObjectByType<SpatialAnchorAligner>();
    }

    private void SubscribeEvents()
    {
        if (aligner != null)
        {
            aligner.Aligned -= OnPositionAligned;
            aligner.Aligned += OnPositionAligned;
        }
        if (pathVisualizer != null)
        {
            pathVisualizer.AccessibilityModeChanged -= OnAccessibilityChanged;
            pathVisualizer.AccessibilityModeChanged += OnAccessibilityChanged;
            pathVisualizer.Arrived -= OnArrived;
            pathVisualizer.Arrived += OnArrived;
        }
    }

    private void UnsubscribeEvents()
    {
        if (aligner != null)
            aligner.Aligned -= OnPositionAligned;
        if (pathVisualizer != null)
        {
            pathVisualizer.AccessibilityModeChanged -= OnAccessibilityChanged;
            pathVisualizer.Arrived -= OnArrived;
        }
    }

    private void OnPositionAligned(PositionFix _)
    {
        if (Time.unscaledTime - lastAutoRefreshTime < AutoRefreshCooldown)
            return;
        lastAutoRefreshTime = Time.unscaledTime;
        RefreshRecommendations(false);
    }

    private void OnAccessibilityChanged(bool _)
    {
        RefreshRecommendations(true);
    }

    private void OnArrived()
    {
        RefreshRecommendations(false);
    }

    public bool IsInterestSelected(CampusPoiCategory category)
    {
        if (profile == null || profile.preferredCategories == null)
            return false;
        string key = category.ToString();
        for (int i = 0; i < profile.preferredCategories.Count; i++)
        {
            if (string.Equals(profile.preferredCategories[i], key, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public void ToggleInterest(CampusPoiCategory category)
    {
        if (profile == null) LoadProfile();
        string key = category.ToString();
        int idx = profile.preferredCategories.FindIndex(c => string.Equals(c, key, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0)
            profile.preferredCategories.RemoveAt(idx);
        else
            profile.preferredCategories.Add(key);

        SaveProfile();
        RefreshRecommendations(true);
    }

    public void ClearInterests()
    {
        if (profile == null) LoadProfile();
        if (profile.preferredCategories.Count == 0)
        {
            RefreshRecommendations(false);
            return;
        }
        profile.preferredCategories.Clear();
        SaveProfile();
        RefreshRecommendations(true);
    }

    public void RecordSelection(string roomCode, CampusBuildingCode building, CampusPoiCategory category)
    {
        if (string.IsNullOrWhiteSpace(roomCode))
            return;

        if (profile == null) LoadProfile();

        string trimmedCode = roomCode.Trim();
        long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        VisitRecord record = profile.visits.Find(v => string.Equals(v.roomCode, trimmedCode, StringComparison.OrdinalIgnoreCase));
        if (record == null)
        {
            record = new VisitRecord
            {
                roomCode = trimmedCode,
                building = CampusPoiMetadata.GetBuildingShortCode(building),
                category = category.ToString(),
                visitCount = 1,
                lastVisitedUnix = nowUnix
            };
            profile.visits.Add(record);
        }
        else
        {
            record.building = CampusPoiMetadata.GetBuildingShortCode(building);
            record.category = category.ToString();
            record.visitCount = Mathf.Max(1, record.visitCount + 1);
            record.lastVisitedUnix = nowUnix;
        }

        SaveProfile();

        if (enableBackendSync && !string.IsNullOrWhiteSpace(backendBaseUrl) && gameObject.activeInHierarchy)
        {
            var visitReq = new BackendVisitRequest
            {
                userId = profile.userId,
                roomCode = record.roomCode,
                building = record.building,
                category = record.category,
                timestampUnix = nowUnix
            };
            StartCoroutine(PostVisitCoroutine(visitReq));
        }
    }

    public void RefreshRecommendations(bool allowBackendFetch = true)
    {
        AutoDiscoverReferences();
        if (destinationManager == null)
            return;

        List<RecommendationCandidate> candidates = destinationManager.GetRecommendationCandidates();
        ComputeLocalRecommendations(candidates);
        LastSourceLabel = "On-Device";
        RecommendationsUpdated?.Invoke(currentRecommendations);

        if (allowBackendFetch &&
            enableBackendSync &&
            !string.IsNullOrWhiteSpace(backendBaseUrl) &&
            gameObject.activeInHierarchy &&
            Time.unscaledTime - lastBackendFetchTime >= minBackendRefreshInterval)
        {
            lastBackendFetchTime = Time.unscaledTime;
            if (activeBackendCoroutine != null)
                StopCoroutine(activeBackendCoroutine);
            activeBackendCoroutine = StartCoroutine(FetchBackendRecommendationsCoroutine(candidates));
        }
    }

    public void ComputeLocalRecommendations(List<RecommendationCandidate> candidates)
    {
        currentRecommendations.Clear();
        if (candidates == null || candidates.Count == 0)
            return;

        if (profile == null) LoadProfile();

        Transform userTr = pathVisualizer != null && pathVisualizer.userTransform != null
            ? pathVisualizer.userTransform
            : (Camera.main != null ? Camera.main.transform : null);
        bool hasUserPos = userTr != null;
        Vector3 userPos = hasUserPos ? userTr.position : Vector3.zero;
        bool pwdMode = pathVisualizer != null && pathVisualizer.PwdAccessibleMode;

        CampusBuildingCode activeBuilding = CampusBuildingCode.All;
        if (CampusBuildingManager.Instance != null && CampusBuildingManager.Instance.ActiveBuildingFilter != CampusBuildingCode.All)
            activeBuilding = CampusBuildingManager.Instance.ActiveBuildingFilter;
        else if (destinationManager != null && destinationManager.ActiveBuildingFilter != CampusBuildingCode.All)
            activeBuilding = destinationManager.ActiveBuildingFilter;

        // Precompute implicit category visit counts from user history
        var categoryVisits = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var visitByCode = new Dictionary<string, VisitRecord>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < profile.visits.Count; i++)
        {
            VisitRecord v = profile.visits[i];
            if (v == null || string.IsNullOrEmpty(v.roomCode)) continue;
            visitByCode[v.roomCode] = v;
            if (!string.IsNullOrEmpty(v.category))
            {
                categoryVisits.TryGetValue(v.category, out int prev);
                categoryVisits[v.category] = prev + Mathf.Max(1, v.visitCount);
            }
        }

        long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var scored = new List<RecommendedPoi>(candidates.Count);

        for (int i = 0; i < candidates.Count; i++)
        {
            RecommendationCandidate c = candidates[i];
            if (c == null || string.IsNullOrEmpty(c.code)) continue;

            // 1. Proximity factor
            float distMeters = -1f;
            float proximityScore;
            bool isNearby = false;
            if (c.hasWorldPosition && hasUserPos)
            {
                Vector2 flatDelta = new Vector2(c.worldPosition.x - userPos.x, c.worldPosition.z - userPos.z);
                distMeters = flatDelta.magnitude;
                float dy = Mathf.Abs(userPos.y - c.worldPosition.y);
                float baseProx = Mathf.Clamp01(1f - distMeters / Mathf.Max(5f, proximityMaxMeters));
                float floorAdj = dy < 2.0f ? 0.15f : -0.15f;
                proximityScore = Mathf.Clamp(baseProx + floorAdj, 0f, 1.15f);
                isNearby = distMeters <= proximityMaxMeters * 0.5f && dy < 2.0f;
            }
            else
            {
                proximityScore = 0.15f;
                if (activeBuilding != CampusBuildingCode.All && c.building == activeBuilding)
                    proximityScore += 0.10f;
            }

            // 2. Interest / Category affinity
            string catName = c.category.ToString();
            bool explicitInterest = IsInterestSelected(c.category);
            float interestScore;
            if (explicitInterest)
            {
                interestScore = 1.0f;
            }
            else
            {
                categoryVisits.TryGetValue(catName, out int catCount);
                interestScore = Mathf.Clamp01(catCount / 5f) * 0.5f;
            }

            // 3. History & Recency
            float historyScore = 0f;
            int visitCount = 0;
            if (visitByCode.TryGetValue(c.code, out VisitRecord rec))
            {
                visitCount = Mathf.Max(1, rec.visitCount);
                float freqNorm = Mathf.Clamp01(Mathf.Log(1f + visitCount) / Mathf.Log(10f));
                double daysSince = Math.Max(0.0, (nowUnix - rec.lastVisitedUnix) / 86400.0);
                float recency = (float)Math.Exp(-daysSince / 7.0);
                historyScore = 0.65f * freqNorm + 0.35f * recency;
            }

            // 4. Accessibility
            float accessScore;
            if (pwdMode)
            {
                if (c.isPwdAccessible)
                {
                    accessScore = 1.0f;
                    if (c.category == CampusPoiCategory.Elevator || c.category == CampusPoiCategory.Ramp)
                        accessScore += 0.25f;
                }
                else
                {
                    accessScore = -0.8f;
                }
            }
            else
            {
                accessScore = 0.2f;
            }

            float totalScore =
                weightProximity * proximityScore +
                weightInterest * interestScore +
                weightHistory * historyScore +
                weightAccessibility * accessScore;

            // Slight boost when building filter matches
            if (activeBuilding != CampusBuildingCode.All && c.building == activeBuilding)
                totalScore += 0.05f;

            string reason = BuildReasonString(c, distMeters, isNearby, explicitInterest, visitCount, pwdMode);

            scored.Add(new RecommendedPoi
            {
                code = c.code,
                displayName = c.displayName,
                reason = reason,
                score = totalScore,
                distanceMeters = distMeters,
                building = c.building,
                category = c.category,
                isPwdAccessible = c.isPwdAccessible,
                fromBackend = false
            });
        }

        scored.Sort((a, b) =>
        {
            int cmp = b.score.CompareTo(a.score);
            if (cmp != 0) return cmp;
            return string.Compare(a.code, b.code, StringComparison.OrdinalIgnoreCase);
        });

        int limit = Mathf.Clamp(maxRecommendations, 1, scored.Count);
        for (int i = 0; i < limit; i++)
            currentRecommendations.Add(scored[i]);
    }

    private static string BuildReasonString(
        RecommendationCandidate c,
        float distMeters,
        bool isNearby,
        bool explicitInterest,
        int visitCount,
        bool pwdMode)
    {
        string catShort = GetCategoryShortLabel(c.category);

        if (pwdMode && c.isPwdAccessible && (c.category == CampusPoiCategory.Elevator || c.category == CampusPoiCategory.Ramp || isNearby))
        {
            if (distMeters >= 0f)
                return $"Accessible \u00B7 {Mathf.RoundToInt(distMeters)}m";
            return $"Accessible \u00B7 {catShort}";
        }

        if (distMeters >= 0f && isNearby)
            return $"{Mathf.RoundToInt(distMeters)}m away \u00B7 {catShort}";

        if (visitCount >= 2)
            return $"Frequent \u00B7 {visitCount} visits";

        if (explicitInterest)
            return $"Matches {GetCategoryPluralLabel(c.category)}";

        if (distMeters >= 0f)
            return $"{Mathf.RoundToInt(distMeters)}m \u00B7 {catShort}";

        if (visitCount == 1)
            return $"Visited \u00B7 {catShort}";

        return $"{CampusPoiMetadata.GetBuildingShortCode(c.building)} \u00B7 {catShort}";
    }

    private static string GetCategoryShortLabel(CampusPoiCategory cat)
    {
        switch (cat)
        {
            case CampusPoiCategory.Classroom:  return "Room";
            case CampusPoiCategory.Laboratory: return "Lab";
            case CampusPoiCategory.Restroom:   return "CR";
            case CampusPoiCategory.Office:     return "Office";
            case CampusPoiCategory.Elevator:   return "Elevator";
            case CampusPoiCategory.Ramp:       return "Ramp";
            case CampusPoiCategory.Stairs:     return "Stairs";
            case CampusPoiCategory.Entrance:   return "Entrance";
            default:                           return "POI";
        }
    }

    private static string GetCategoryPluralLabel(CampusPoiCategory cat)
    {
        switch (cat)
        {
            case CampusPoiCategory.Classroom:  return "Classrooms";
            case CampusPoiCategory.Laboratory: return "Labs";
            case CampusPoiCategory.Restroom:   return "Restrooms";
            case CampusPoiCategory.Office:     return "Offices";
            case CampusPoiCategory.Elevator:   return "Elevators";
            case CampusPoiCategory.Ramp:       return "Ramps";
            default:                           return cat.ToString();
        }
    }

    private IEnumerator FetchBackendRecommendationsCoroutine(List<RecommendationCandidate> candidates)
    {
        if (candidates == null || candidates.Count == 0)
            yield break;

        Transform userTr = pathVisualizer != null && pathVisualizer.userTransform != null
            ? pathVisualizer.userTransform
            : (Camera.main != null ? Camera.main.transform : null);
        bool hasUserPos = userTr != null;
        Vector3 userPos = hasUserPos ? userTr.position : Vector3.zero;
        bool pwdMode = pathVisualizer != null && pathVisualizer.PwdAccessibleMode;

        CampusBuildingCode activeBuilding = CampusBuildingCode.All;
        if (CampusBuildingManager.Instance != null && CampusBuildingManager.Instance.ActiveBuildingFilter != CampusBuildingCode.All)
            activeBuilding = CampusBuildingManager.Instance.ActiveBuildingFilter;
        else if (destinationManager != null)
            activeBuilding = destinationManager.ActiveBuildingFilter;

        var reqPayload = new BackendRecommendRequest
        {
            userId = profile.userId,
            pwdMode = pwdMode,
            activeBuilding = CampusPoiMetadata.GetBuildingShortCode(activeBuilding),
            maxResults = maxRecommendations,
            preferredCategories = new List<string>(profile.preferredCategories),
            visits = new List<VisitRecord>(profile.visits)
        };

        var candidateByCode = new Dictionary<string, RecommendationCandidate>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < candidates.Count; i++)
        {
            RecommendationCandidate c = candidates[i];
            if (c == null || string.IsNullOrEmpty(c.code)) continue;
            candidateByCode[c.code] = c;

            float dist = -1f;
            float dy = 0f;
            if (c.hasWorldPosition && hasUserPos)
            {
                dist = Vector2.Distance(new Vector2(c.worldPosition.x, c.worldPosition.z), new Vector2(userPos.x, userPos.z));
                dy = Mathf.Abs(userPos.y - c.worldPosition.y);
            }

            reqPayload.candidates.Add(new BackendCandidateDto
            {
                code = c.code,
                displayName = c.displayName,
                building = CampusPoiMetadata.GetBuildingShortCode(c.building),
                category = c.category.ToString(),
                floorNumber = c.floorNumber,
                isPwdAccessible = c.isPwdAccessible,
                hasWorldPosition = c.hasWorldPosition && hasUserPos,
                distanceMeters = dist,
                floorDelta = dy
            });
        }

        string url = backendBaseUrl.TrimEnd('/') + "/api/recommendations";
        string jsonBody = JsonUtility.ToJson(reqPayload);

        using (var request = new UnityWebRequest(url, UnityWebRequest.kHttpVerbPOST))
        {
            byte[] bodyRaw = Encoding.UTF8.GetBytes(jsonBody);
            request.uploadHandler = new UploadHandlerRaw(bodyRaw);
            request.downloadHandler = new DownloadHandlerBuffer();
            request.SetRequestHeader("Content-Type", "application/json");
            request.timeout = Mathf.Max(1, Mathf.CeilToInt(backendTimeoutSeconds));

            yield return request.SendWebRequest();

            if (request.result != UnityWebRequest.Result.Success)
            {
                LastSourceLabel = "On-Device";
                yield break;
            }

            string responseJson = request.downloadHandler != null ? request.downloadHandler.text : "";
            if (string.IsNullOrWhiteSpace(responseJson))
                yield break;

            BackendRecommendResponse parsed = null;
            try
            {
                parsed = JsonUtility.FromJson<BackendRecommendResponse>(responseJson);
            }
            catch (Exception)
            {
                parsed = null;
            }

            if (parsed == null || parsed.items == null || parsed.items.Count == 0)
                yield break;

            var backendResults = new List<RecommendedPoi>(parsed.items.Count);
            for (int i = 0; i < parsed.items.Count; i++)
            {
                BackendRecommendedItemDto item = parsed.items[i];
                if (item == null || string.IsNullOrEmpty(item.code)) continue;

                candidateByCode.TryGetValue(item.code, out RecommendationCandidate matched);
                backendResults.Add(new RecommendedPoi
                {
                    code = item.code,
                    displayName = !string.IsNullOrEmpty(item.displayName)
                        ? item.displayName
                        : (matched != null ? matched.displayName : item.code),
                    reason = item.reason ?? "Recommended",
                    score = item.score,
                    distanceMeters = item.distanceMeters,
                    building = matched != null ? matched.building : CampusBuildingCode.M,
                    category = matched != null ? matched.category : CampusPoiCategory.Other,
                    isPwdAccessible = matched != null ? matched.isPwdAccessible : true,
                    fromBackend = true
                });
            }

            if (backendResults.Count > 0)
            {
                currentRecommendations.Clear();
                int count = Mathf.Min(maxRecommendations, backendResults.Count);
                for (int i = 0; i < count; i++)
                    currentRecommendations.Add(backendResults[i]);

                LastSourceLabel = "Server Sync";
                RecommendationsUpdated?.Invoke(currentRecommendations);
            }
        }
    }

    private IEnumerator PostVisitCoroutine(BackendVisitRequest visitReq)
    {
        if (visitReq == null || string.IsNullOrWhiteSpace(backendBaseUrl))
            yield break;

        string url = backendBaseUrl.TrimEnd('/') + "/api/visits";
        string jsonBody = JsonUtility.ToJson(visitReq);

        using (var request = new UnityWebRequest(url, UnityWebRequest.kHttpVerbPOST))
        {
            byte[] bodyRaw = Encoding.UTF8.GetBytes(jsonBody);
            request.uploadHandler = new UploadHandlerRaw(bodyRaw);
            request.downloadHandler = new DownloadHandlerBuffer();
            request.SetRequestHeader("Content-Type", "application/json");
            request.timeout = Mathf.Max(1, Mathf.CeilToInt(backendTimeoutSeconds));

            yield return request.SendWebRequest();
        }
    }

    private void LoadProfile()
    {
        if (File.Exists(ProfileFilePath))
        {
            try
            {
                string json = File.ReadAllText(ProfileFilePath);
                if (!string.IsNullOrWhiteSpace(json))
                {
                    var loaded = JsonUtility.FromJson<UserRecommendationProfile>(json);
                    if (loaded != null)
                    {
                        profile = loaded;
                        if (profile.preferredCategories == null)
                            profile.preferredCategories = new List<string>();
                        if (profile.visits == null)
                            profile.visits = new List<VisitRecord>();
                    }
                }
            }
            catch (Exception)
            {
                profile = new UserRecommendationProfile();
            }
        }

        if (profile == null)
            profile = new UserRecommendationProfile();

        if (string.IsNullOrWhiteSpace(profile.userId))
        {
            profile.userId = PlayerPrefs.GetString("ar_campus_user_id", "");
            if (string.IsNullOrWhiteSpace(profile.userId))
            {
                profile.userId = SystemInfo.deviceUniqueIdentifier;
                if (string.IsNullOrWhiteSpace(profile.userId) || profile.userId == SystemInfo.unsupportedIdentifier)
                    profile.userId = Guid.NewGuid().ToString("N");
                PlayerPrefs.SetString("ar_campus_user_id", profile.userId);
                PlayerPrefs.Save();
            }
            SaveProfile();
        }
    }

    private void SaveProfile()
    {
        try
        {
            string dir = Path.GetDirectoryName(ProfileFilePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(ProfileFilePath, JsonUtility.ToJson(profile, true));
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[CampusRecommendationEngine] Failed to save profile: {ex.Message}");
        }
    }
}
