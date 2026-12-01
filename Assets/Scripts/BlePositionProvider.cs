using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.XR.ARFoundation;

/// <summary>
/// Real-beacon position source. Each ESP32 is a known re-anchor point at a CAD position.
///
/// How it decides to snap (v2):
///  * Per beacon it smooths RSSI over a short window.
///  * Only the STRONGEST beacon is considered, and another beacon must beat it by
///    switchMarginDb to take over (no flip-flopping between two neighbours).
///  * It waits for you to pass the beacon: it snaps at the RSSI PEAK (closest approach),
///    i.e. when RSSI has dropped peakDropDb below the peak, or immediately when you are
///    right at it (closeEnoughRssi), or when you linger near it (maxTrackSeconds).
///    The peak must reach snapRssiThreshold, so distant beacons never snap.
///  * Walking-lag correction: by the time the peak is detected you have walked on. ARCore
///    tracks that motion accurately, so the fix is anchor + (distance walked since the peak).
///  * Fixes carry POSITION ONLY (no heading). Heading is calibrated once at the entrance
///    with the MockPositionProvider button; later snaps keep it.
/// </summary>
public class BlePositionProvider : MonoBehaviour, IPositionProvider
{
    [Serializable]
    public struct BeaconEntry
    {
        [Tooltip("BLE: advertised name (e.g. ESP32_ENTRANCE). Wi-Fi: optional SSID (if unique) or label.")]
        public string advertisedName;
        [Tooltip("Check ON to match a Wi-Fi repeater/AP (by BSSID in macAddress or SSID in advertisedName) instead of a BLE beacon.")]
        public bool isWifiAp;
        [Tooltip("Empty GameObject on the CAD floor where people pass the beacon. Blue arrow = direction the user faces.")]
        public Transform anchor;
        [Tooltip("BLE: optional MAC. Wi-Fi: AP BSSID (MAC, e.g. aa:bb:cc:dd:ee:ff) — recommended when multiple repeaters share an SSID.")]
        public string macAddress;
    }

    public event Action<PositionFix> FixReceived;

    [Header("References")]
    [SerializeField] private RadioScanner scanner;
    [Tooltip("Main Camera (XR Origin > Camera Offset > Main Camera). Used for the walking-lag correction. Leave empty to turn that correction off.")]
    [SerializeField] private Transform userTransform;
    [Tooltip("Automatically register all BleSpotGizmo anchors (e.g. BLE_Spot_M1F_04 -> M1F_04) at runtime if not already listed in Beacons.")]
    [SerializeField] private bool autoRegisterBleSpotAnchors = true;
    [SerializeField] private List<BeaconEntry> beacons = new List<BeaconEntry>();

    [Header("Snap rules (tune from the range test)")]
    [Tooltip("Smoothed RSSI (dBm) the beacon must REACH while you pass it. About the RSSI measured at the farthest pass-by distance you still want to snap, minus ~3 dB.")]
    [SerializeField] private float snapRssiThreshold = -72f;
    [Tooltip("Snap immediately at or above this RSSI (you are right at the beacon). About the RSSI measured at 1 m, line of sight.")]
    [SerializeField] private float closeEnoughRssi = -55f;
    [Tooltip("Start watching for the peak this many dB below the snap threshold.")]
    [SerializeField] private float trackStartMarginDb = 5f;
    [Tooltip("Snap when RSSI has fallen this many dB below the peak (you have passed the beacon).")]
    [SerializeField] private float peakDropDb = 3f;
    [Tooltip("If you stay near the beacon this long without RSSI dropping, snap anyway.")]
    [SerializeField] private float maxTrackSeconds = 3.5f;
    [Tooltip("A different beacon must be this many dB stronger to replace the current candidate.")]
    [SerializeField] private float switchMarginDb = 6f;
    [Tooltip("After a snap, the beacon re-arms once RSSI falls this far below the snap threshold.")]
    [SerializeField] private float rearmDropDb = 8f;
    [Tooltip("...or after this many seconds, whichever comes first.")]
    [SerializeField] private float resnapCooldownSeconds = 30f;

    [Header("St. Miguel 1F & Initial Lock")]
    [SerializeField] private bool autoBindMiguel1FSpots = true;
    [SerializeField] private float initialLockRssiThreshold = -78f;
    [SerializeField] private float initialLockSeconds = 1.2f;
    [SerializeField] private bool useCompassOnFirstBleFix = true;

    [Header("Smoothing")]
    [SerializeField] private float windowSeconds = 1.2f;
    [SerializeField] private int minSamples = 3;
    [Tooltip("Wi-Fi scans arrive less frequently than BLE on Android; use a longer window and 1+ sample.")]
    [SerializeField] private float wifiWindowSeconds = 8.0f;
    [SerializeField] private int wifiMinSamples = 1;

    [Header("Fix")]
    [SerializeField] private float fixAccuracyMeters = 2.0f;
    [SerializeField] private float maxCompensationMeters = 4f;
    [Tooltip("BLE has no direction. Leave OFF for real use (calibrate heading with the mock button). ON = for the FIRST fix only, assume the user faces the anchor's blue arrow.")]
    [SerializeField] private bool firstFixUsesAnchorHeading = false;

    [Header("Building Proximity Gate")]
    [Tooltip("Minimum smoothed RSSI (dBm) from any registered building beacon to treat the user as inside a campus building.")]
    [SerializeField] private float inBuildingRssiThreshold = -82f;
    [Tooltip("Seconds to stay unlocked after the last in-range beacon signal so brief BLE scan gaps do not flicker navigation off.")]
    [SerializeField] private float beaconLostGraceSeconds = 12f;

    [Header("Debug")]
    [SerializeField] private bool showDebugLabel = true;

    private struct Sample { public float time; public int rssi; }
    private struct HistoryPoint { public float time; public Vector3 localPos; }

    private class BeaconState
    {
        public readonly Queue<Sample> samples = new Queue<Sample>();
        public float smoothed = float.NaN;
        public bool tracking;
        public float trackStart, peak, peakTime;
        public bool armed = true;
        public float lastSnapTime = -999f;
    }

    private const string SpotOverridePrefPrefix = "ARCampusGuide.SpotOverride.";
    private const string CompassBearingPrefKey = "ARCampusGuide.UnityZCompassBearingDeg";

    private readonly Dictionary<string, int> nameToIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> addrToIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> wifiBssidToIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> wifiSsidToIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    private readonly List<HistoryPoint> history = new List<HistoryPoint>();
    private readonly List<Transform> miguel1FSpots = new List<Transform>();
    private BeaconState[] states = new BeaconState[0];
    private int candidate = -1;
    private int lastSnappedIndex = -1;
    private float lastSnapWallTime = -999f;
    private float nextEval, nextHistory;
    private bool hasSnapped;
    private string lastFixText = "no snap yet";
    private string strongestWifiSsid = "";
    private string strongestWifiBssid = "";
    private int strongestWifiRssi = -999;
    private float strongestWifiTime = -999f;
    private float lastInRangeTime = -999f;
    private float lastBestRssi = float.NegativeInfinity;
    private string lastInRangeBeaconName = "";

    public bool IsNearBeacon => lastInRangeTime >= 0f && (Time.time - lastInRangeTime) <= beaconLostGraceSeconds;
    public float StrongestBeaconRssi => lastBestRssi;
    public string NearestBeaconName => lastInRangeBeaconName;
    public bool HasConfiguredBeacons => beacons != null && beacons.Count > 0;

    public IReadOnlyList<BeaconEntry> Beacons => beacons;
    public IReadOnlyList<Transform> Miguel1FSpots => miguel1FSpots;
    public int CurrentCandidateIndex => candidate;
    public int LastSnappedIndex => lastSnappedIndex;
    public float LastSnapTime => lastSnapWallTime;
    public bool HasSnapped => hasSnapped;
    public float InitialLockDurationSeconds => initialLockSeconds;
    public bool IsTrackingCandidate => candidate >= 0 && candidate < states.Length && states[candidate].tracking;

    public bool TryGetSmoothedRssi(int index, out float rssi)
    {
        if (states != null && index >= 0 && index < states.Length && !float.IsNaN(states[index].smoothed))
        {
            rssi = states[index].smoothed;
            return true;
        }
        rssi = float.NaN;
        return false;
    }

    public bool HasRecentConfiguredBeaconSignal(float maxAgeSeconds = 3.5f)
    {
        if (states == null || beacons == null) return false;
        float now = Time.time;
        int count = Mathf.Min(states.Length, beacons.Count);
        for (int i = 0; i < count; i++)
        {
            if (beacons[i].isWifiAp || beacons[i].anchor == null) continue;
            foreach (Sample s in states[i].samples)
            {
                if (now - s.time <= maxAgeSeconds && s.rssi >= initialLockRssiThreshold)
                    return true;
            }
        }
        return false;
    }

    private void Awake()
    {
        if (useCompassOnFirstBleFix)
            CompassHeading.EnsureStarted();

        // Clamp legacy overly-strict scene serialized thresholds so ceiling/hallway beacons snap reliably.
        if (snapRssiThreshold > -70f || closeEnoughRssi > -53f || maxTrackSeconds > 4.5f)
        {
            if (snapRssiThreshold > -70f) snapRssiThreshold = -72f;
            if (closeEnoughRssi > -53f) closeEnoughRssi = -55f;
            if (maxTrackSeconds > 4.5f) maxTrackSeconds = 3.5f;
            Debug.Log($"[BlePositionProvider] Adjusted legacy snap thresholds to snap={snapRssiThreshold:0} dBm, close={closeEnoughRssi:0} dBm, maxTrack={maxTrackSeconds:0.0}s.");
        }

        EnsureMiguel1FSpotBindings();
        Rebuild();
    }

    private void EnsureMiguel1FSpotBindings()
    {
        miguel1FSpots.Clear();
        foreach (Transform t in FindObjectsByType<Transform>(FindObjectsInactive.Include))
        {
            if (t == null || string.IsNullOrEmpty(t.gameObject.scene.name)) continue;
            if (t.name.StartsWith("BLE_Spot_M1F_", StringComparison.OrdinalIgnoreCase))
                miguel1FSpots.Add(t);
        }
        miguel1FSpots.Sort((a, b) => string.Compare(a.name, b.name, StringComparison.OrdinalIgnoreCase));

        if (!autoBindMiguel1FSpots || miguel1FSpots.Count == 0)
            return;

        int spotCount = Mathf.Min(5, miguel1FSpots.Count);
        var autoSlotNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < spotCount; i++)
            autoSlotNames.Add($"BEACON_{i + 1:00}");

        var savedMacByName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var inspectorEntryBySpot = new Dictionary<Transform, BeaconEntry>();
        var extraBleEntries = new List<BeaconEntry>();
        var wifiEntries = new List<BeaconEntry>();
        foreach (BeaconEntry b in beacons)
        {
            if (b.isWifiAp)
            {
                wifiEntries.Add(b);
                continue;
            }
            string key = (b.advertisedName ?? "").Trim();
            if (!string.IsNullOrEmpty(key) && !string.IsNullOrEmpty(b.macAddress))
                savedMacByName[key] = b.macAddress.Trim();
            if (b.anchor != null && !string.IsNullOrEmpty(key) && !inspectorEntryBySpot.ContainsKey(b.anchor))
                inspectorEntryBySpot[b.anchor] = b;
            if (!string.IsNullOrEmpty(key) && !autoSlotNames.Contains(key))
                extraBleEntries.Add(b);
        }

        beacons.Clear();
        var consumedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < spotCount; i++)
        {
            Transform spot = miguel1FSpots[i];
            BleSpotGizmo gizmo = spot != null ? spot.GetComponent<BleSpotGizmo>() : null;

            string bName;
            if (gizmo != null && !string.IsNullOrWhiteSpace(gizmo.assignedBeaconName))
                bName = gizmo.assignedBeaconName.Trim();
            else if (spot != null && inspectorEntryBySpot.TryGetValue(spot, out BeaconEntry inspEntry))
                bName = inspEntry.advertisedName.Trim();
            else
                bName = $"BEACON_{i + 1:00}";

            consumedNames.Add(bName);

            int slot = PlayerPrefs.GetInt(SpotOverridePrefPrefix + bName, i);
            Transform anchor = (slot >= 0 && slot < miguel1FSpots.Count) ? miguel1FSpots[slot] : null;

            string mac = "";
            if (gizmo != null && !string.IsNullOrWhiteSpace(gizmo.assignedMacAddress))
                mac = gizmo.assignedMacAddress.Trim();
            else if (spot != null && inspectorEntryBySpot.TryGetValue(spot, out BeaconEntry inspMacEntry) && !string.IsNullOrWhiteSpace(inspMacEntry.macAddress))
                mac = inspMacEntry.macAddress.Trim();
            else if (savedMacByName.TryGetValue(bName, out string existingMac))
                mac = existingMac;

            beacons.Add(new BeaconEntry
            {
                advertisedName = bName,
                isWifiAp = false,
                anchor = anchor,
                macAddress = mac
            });
        }

        foreach (BeaconEntry extra in extraBleEntries)
        {
            string key = (extra.advertisedName ?? "").Trim();
            if (!string.IsNullOrEmpty(key) && !consumedNames.Contains(key))
                beacons.Add(extra);
        }
        beacons.AddRange(wifiEntries);
    }

    private void Rebuild()
    {
        if (autoRegisterBleSpotAnchors)
            RegisterBleSpotAnchors();

        states = new BeaconState[beacons.Count];
        nameToIndex.Clear();
        addrToIndex.Clear();
        wifiBssidToIndex.Clear();
        wifiSsidToIndex.Clear();
        for (int i = 0; i < beacons.Count; i++)
        {
            states[i] = new BeaconState();
            string n = (beacons[i].advertisedName ?? "").Trim();
            string m = (beacons[i].macAddress ?? "").Trim();
            if (beacons[i].isWifiAp)
            {
                if (m.Length > 0) wifiBssidToIndex[m] = i;
                else if (n.Length > 0) wifiSsidToIndex[n] = i;
            }
            else
            {
                if (n.Length > 0)
                {
                    nameToIndex[n] = i;
                    if (scanner != null)
                        scanner.RegisterAllowedBleName(n);
                }
                if (m.Length > 0) addrToIndex[m] = i;
            }
        }

        // Pass 2: register fallback aliases after all primary names so aliases never shadow a primary advertisedName.
        for (int i = 0; i < beacons.Count; i++)
        {
            if (beacons[i].isWifiAp)
                continue;

            string n = (beacons[i].advertisedName ?? "").Trim();
            if (n.Length > 0)
            {
                if (n.StartsWith("BEACON_0", StringComparison.OrdinalIgnoreCase) && n.Length == 9 && char.IsDigit(n[8]))
                {
                    char d = n[8];
                    TryAddNameAlias("BEACON_" + d, i);
                    TryAddNameAlias("ESP32_0" + d, i);
                    TryAddNameAlias("ESP32_" + d, i);
                }
                if (!n.StartsWith("BLE_Spot_", StringComparison.OrdinalIgnoreCase))
                    TryAddNameAlias("BLE_Spot_" + n, i);
            }

            if (beacons[i].anchor != null)
            {
                string anchorName = beacons[i].anchor.name.Trim();
                if (anchorName.StartsWith("BLE_Spot_", StringComparison.OrdinalIgnoreCase))
                {
                    string spotShortName = anchorName.Substring("BLE_Spot_".Length);
                    if (spotShortName.Length > 0)
                    {
                        TryAddNameAlias(spotShortName, i);
                        if (spotShortName.StartsWith("M1F_0", StringComparison.OrdinalIgnoreCase) &&
                            spotShortName.Length == 6 &&
                            char.IsDigit(spotShortName[5]))
                        {
                            char d = spotShortName[5];
                            TryAddNameAlias("BEACON_0" + d, i);
                            TryAddNameAlias("BEACON_" + d, i);
                            TryAddNameAlias("ESP32_0" + d, i);
                            TryAddNameAlias("ESP32_" + d, i);
                        }
                    }
                    TryAddNameAlias(anchorName, i);
                }
            }
        }
        candidate = -1;
    }

    private void TryAddNameAlias(string alias, int index)
    {
        if (!nameToIndex.ContainsKey(alias))
            nameToIndex[alias] = index;
    }

    private void RegisterBleSpotAnchors()
    {
        int managedCount = autoBindMiguel1FSpots ? Mathf.Min(5, miguel1FSpots.Count) : 0;
        BleSpotGizmo[] spots = FindObjectsByType<BleSpotGizmo>(FindObjectsInactive.Include);
        for (int s = 0; s < spots.Length; s++)
        {
            BleSpotGizmo spot = spots[s];
            if (spot == null || string.IsNullOrEmpty(spot.gameObject.scene.name))
                continue;

            bool isManagedMiguelSlot = false;
            for (int k = 0; k < managedCount; k++)
            {
                if (miguel1FSpots[k] == spot.transform)
                {
                    isManagedMiguelSlot = true;
                    break;
                }
            }
            if (isManagedMiguelSlot)
                continue;

            string rawName = spot.gameObject.name.Trim();
            string shortName = rawName.StartsWith("BLE_Spot_", StringComparison.OrdinalIgnoreCase)
                ? rawName.Substring("BLE_Spot_".Length)
                : rawName;
            if (string.IsNullOrEmpty(shortName))
                continue;

            string effectiveName = (spot.assignedBeaconName ?? "").Trim();
            if (string.IsNullOrEmpty(effectiveName))
                effectiveName = shortName;
            string mac = (spot.assignedMacAddress ?? "").Trim();

            bool alreadyListed = false;
            for (int i = 0; i < beacons.Count; i++)
            {
                if (beacons[i].anchor == spot.transform ||
                    string.Equals(beacons[i].advertisedName, effectiveName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(beacons[i].advertisedName, shortName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(beacons[i].advertisedName, rawName, StringComparison.OrdinalIgnoreCase))
                {
                    alreadyListed = true;
                    break;
                }
            }
            if (alreadyListed)
                continue;

            beacons.Add(new BeaconEntry
            {
                advertisedName = effectiveName,
                isWifiAp = false,
                anchor = spot.transform,
                macAddress = mac
            });
        }
    }

    private void OnEnable()
    {
        if (scanner == null) { Debug.LogWarning("[BlePositionProvider] Scanner is not assigned."); return; }
        scanner.Drained += OnDrained;
    }

    private void OnDisable() { if (scanner != null) scanner.Drained -= OnDrained; }

    // A packet may carry the name or not (depends on scan-response timing). The first named packet
    // teaches us the address, so later nameless packets from the same board are still counted.
    private int IndexFor(BleAdv adv)
    {
        int i;
        if (!string.IsNullOrEmpty(adv.n) && nameToIndex.TryGetValue(adv.n, out i))
        {
            if (!string.IsNullOrEmpty(adv.a)) addrToIndex[adv.a] = i;
            return i;
        }
        if (!string.IsNullOrEmpty(adv.a) && addrToIndex.TryGetValue(adv.a, out i)) return i;
        return -1;
    }

    private int IndexForWifi(WifiAp ap)
    {
        int i;
        if (!string.IsNullOrEmpty(ap.b) && wifiBssidToIndex.TryGetValue(ap.b.Trim(), out i)) return i;
        if (!string.IsNullOrEmpty(ap.s) && wifiSsidToIndex.TryGetValue(ap.s.Trim(), out i)) return i;
        return -1;
    }

    private void OnDrained(RadioDrain d)
    {
        if (states == null || states.Length != beacons.Count) Rebuild();
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        float now = Time.time;
        foreach (BleAdv adv in d.ble)
        {
            int i = IndexFor(adv);
            if (i < 0) continue;
            float age = Mathf.Clamp((nowMs - adv.t) / 1000f, 0f, 5f);
            states[i].samples.Enqueue(new Sample { time = now - age, rssi = adv.r });
        }

        if (d.wifiScans == null) return;
        foreach (WifiScan scan in d.wifiScans)
        {
            if (scan == null || scan.aps == null) continue;
            float age = Mathf.Clamp((nowMs - scan.t) / 1000f, 0f, 8f);
            float sampleTime = now - age;
            foreach (WifiAp ap in scan.aps)
            {
                if (ap == null) continue;
                if (now - strongestWifiTime > 10f || ap.r > strongestWifiRssi)
                {
                    strongestWifiSsid = string.IsNullOrEmpty(ap.s) ? "(hidden)" : ap.s;
                    strongestWifiBssid = ap.b ?? "";
                    strongestWifiRssi = ap.r;
                    strongestWifiTime = now;
                }
                int i = IndexForWifi(ap);
                if (i < 0) continue;
                states[i].samples.Enqueue(new Sample { time = sampleTime, rssi = ap.r });
            }
        }
    }

    private void Update()
    {
        float now = Time.time;
        RecordHistory(now);
        if (now < nextEval) return;
        nextEval = now + 0.2f;
        Evaluate(now);
    }

    private void Evaluate(float now)
    {
        int best = -1;
        float bestVal = float.NegativeInfinity;
        float rearmBelow = snapRssiThreshold - rearmDropDb;

        for (int i = 0; i < states.Length; i++)
        {
            BeaconState s = states[i];
            if (i >= beacons.Count || beacons[i].anchor == null)
            {
                s.samples.Clear();
                s.smoothed = float.NaN;
                s.tracking = false;
                continue;
            }

            float win = beacons[i].isWifiAp ? wifiWindowSeconds : windowSeconds;
            int minS = beacons[i].isWifiAp ? wifiMinSamples : minSamples;
            while (s.samples.Count > 0 && now - s.samples.Peek().time > win) s.samples.Dequeue();

            if (s.samples.Count < minS) s.smoothed = float.NaN;
            else
            {
                float sum = 0f;
                foreach (Sample smp in s.samples) sum += smp.rssi;
                s.smoothed = sum / s.samples.Count;
                if (s.smoothed > bestVal) { bestVal = s.smoothed; best = i; }
            }

            if (!s.armed && (float.IsNaN(s.smoothed) || s.smoothed < rearmBelow || now - s.lastSnapTime >= resnapCooldownSeconds))
                s.armed = true;
        }

        lastBestRssi = bestVal;
        if (best >= 0 && bestVal >= inBuildingRssiThreshold)
        {
            lastInRangeTime = now;
            BeaconEntry bestEntry = beacons[best];
            lastInRangeBeaconName = !string.IsNullOrEmpty(bestEntry.advertisedName)
                ? bestEntry.advertisedName
                : bestEntry.macAddress;
        }

        // Candidate selection with hysteresis: keep the current beacon unless another is clearly stronger.
        if (candidate >= states.Length) candidate = -1;
        if (candidate >= 0 && (beacons[candidate].anchor == null || float.IsNaN(states[candidate].smoothed)))
        {
            states[candidate].tracking = false;
            candidate = -1;
        }
        if (candidate < 0) candidate = best;
        else if (best >= 0 && best != candidate && states[best].smoothed >= states[candidate].smoothed + switchMarginDb)
        {
            states[candidate].tracking = false;
            candidate = best;
        }
        if (candidate < 0) return;

        BeaconState c = states[candidate];
        float sm = c.smoothed;
        float watchFloor = !hasSnapped
            ? Mathf.Min(snapRssiThreshold - trackStartMarginDb, initialLockRssiThreshold)
            : (snapRssiThreshold - trackStartMarginDb);
        if (sm < watchFloor) { c.tracking = false; return; }

        bool arReady = Application.platform != RuntimePlatform.Android ||
                       ARSession.state == ARSessionState.SessionTracking;
        if (!hasSnapped && (UIManager.IsMainMenuActive || !arReady))
        {
            c.tracking = false;
            return;
        }

        if (!c.tracking) { c.tracking = true; c.trackStart = now; c.peak = sm; c.peakTime = now; }
        else if (sm > c.peak) { c.peak = sm; c.peakTime = now; }

        if (!hasSnapped && c.armed && sm >= initialLockRssiThreshold)
        {
            if (sm >= closeEnoughRssi || now - c.trackStart >= initialLockSeconds)
            {
                Fire(candidate, now, allowWalkCompensation: false);
                return;
            }
        }

        if (!c.armed || c.peak < snapRssiThreshold) return;

        bool atBeacon = sm >= closeEnoughRssi;
        bool passed = c.peak - sm >= peakDropDb;
        bool lingering = now - c.trackStart >= maxTrackSeconds;
        if (atBeacon || passed || lingering) Fire(candidate, now);
    }

    private void Fire(int index, float now, bool allowWalkCompensation = true)
    {
        BeaconState c = states[index];
        c.armed = false;
        c.tracking = false;
        c.lastSnapTime = now;

        BeaconEntry e = beacons[index];
        if (e.anchor == null)
        {
            Debug.LogWarning("[BlePositionProvider] Beacon '" + e.advertisedName + "' has no Anchor assigned.");
            return;
        }

        float win = e.isWifiAp ? wifiWindowSeconds : windowSeconds;
        Vector3 pos = e.anchor.position;
        float walked = 0f;
        if (allowWalkCompensation && hasSnapped && userTransform != null && userTransform.parent != null &&
            TryGetLocalAt(c.peakTime - win * 0.5f, out Vector3 localAtPeak))
        {
            Vector3 delta = userTransform.parent.TransformDirection(userTransform.localPosition - localAtPeak);
            delta.y = 0f;
            delta = Vector3.ClampMagnitude(delta, maxCompensationMeters);
            pos += delta;
            walked = delta.magnitude;
        }

        bool first = !hasSnapped;
        hasSnapped = true;
        lastSnappedIndex = index;
        lastSnapWallTime = Time.time;
        lastInRangeTime = now;

        Vector3 f = e.anchor.forward; f.y = 0f;
        float yaw = f.sqrMagnitude > 1e-4f ? Mathf.Atan2(f.x, f.z) * Mathf.Rad2Deg : e.anchor.eulerAngles.y;
        bool useHeading = first && firstFixUsesAnchorHeading;

        if (first && useCompassOnFirstBleFix && CompassHeading.TryGetAzimuthDeg(out float compassDeg))
        {
            float unityZDeg = PlayerPrefs.GetFloat(CompassBearingPrefKey, 340f);
            yaw = Mathf.DeltaAngle(unityZDeg, compassDeg);
            useHeading = true;
        }

        string label = !string.IsNullOrEmpty(e.advertisedName) ? e.advertisedName : e.macAddress;
        lastFixText = $"Snap: {label} @ {e.anchor.name} ({c.peak:0} dBm, walked {walked:0.0}m)";
        FixReceived?.Invoke(new PositionFix
        {
            position = pos,
            hasHeading = useHeading,
            headingDeg = yaw,
            accuracyMeters = fixAccuracyMeters,
            sourceId = (e.isWifiAp ? "wifi:" : "ble:") + label
        });
    }

    // ---- short history of the camera's position (in its parent's space, so alignment jumps don't matter) ----
    private void RecordHistory(float now)
    {
        if (userTransform == null || now < nextHistory) return;
        nextHistory = now + 0.1f;
        history.Add(new HistoryPoint { time = now, localPos = userTransform.localPosition });
        float keep = maxTrackSeconds + Mathf.Max(windowSeconds, wifiWindowSeconds) + 2f;
        int remove = 0;
        while (remove < history.Count && now - history[remove].time > keep) remove++;
        if (remove > 0) history.RemoveRange(0, remove);
    }

    private bool TryGetLocalAt(float time, out Vector3 p)
    {
        p = Vector3.zero;
        if (history.Count == 0 || time < history[0].time - 0.3f) return false;
        int bestI = 0;
        float bestD = float.MaxValue;
        for (int i = 0; i < history.Count; i++)
        {
            float d = Mathf.Abs(history[i].time - time);
            if (d < bestD) { bestD = d; bestI = i; }
        }
        p = history[bestI].localPos;
        return true;
    }

    private void OnGUI()
    {
        if (!showDebugLabel || UIManager.IsMainMenuActive || !NavigationHUD.DebugOverlaysVisible ||
            NavigationHUD.ActiveDebugTab != NavigationHUD.DebugOverlayTab.Radio) return;
        float s = 2.5f;
        GUI.matrix = Matrix4x4.Scale(new Vector3(s, s, 1f));

        string line;
        if (candidate >= 0 && candidate < states.Length && !float.IsNaN(states[candidate].smoothed))
        {
            BeaconState c = states[candidate];
            string kind = beacons[candidate].isWifiAp ? "Wi-Fi" : "BLE";
            string label = !string.IsNullOrEmpty(beacons[candidate].advertisedName)
                ? beacons[candidate].advertisedName
                : beacons[candidate].macAddress;
            line = $"{kind}: {label} {c.smoothed:0} dBm";
            if (c.tracking) line += $"  tracking, peak {c.peak:0}";
            if (!c.armed) line += "  (locked)";
        }
        else
        {
            string scannerState = scanner != null ? scanner.Status : "no scanner";
            line = $"BLE/Wi-Fi: no known beacon ({scannerState})";
            if (scanner != null)
            {
                foreach (var kv in scanner.BeaconsSeen)
                {
                    if (Time.time - kv.Value.lastSeenTime < 3f)
                    {
                        string seenName = string.IsNullOrEmpty(kv.Value.name) ? kv.Key : kv.Value.name;
                        line += $"\nSeen: {seenName} ({kv.Value.rssi} dBm)";
                        break;
                    }
                }
            }
        }
        if (Time.time - strongestWifiTime < 15f)
            line += $"\nTop Wi-Fi: {strongestWifiSsid} [{strongestWifiBssid}] {strongestWifiRssi} dBm";
        line += $"\nsnap {snapRssiThreshold:0} / lock {initialLockRssiThreshold:0}\n{lastFixText}";
        float areaH = miguel1FSpots.Count > 0 ? 295f : 140f;
        GUILayout.BeginArea(new Rect(8, 96, 330, areaH), GUI.skin.box);
        GUILayout.Label(line);
        if (scanner != null && GUILayout.Button("Restart Scanner"))
            scanner.RestartScanning();

        if (miguel1FSpots.Count > 0)
        {
            GUILayout.Label("Miguel 1F Beacons (tap spot to remap):");
            for (int i = 0; i < beacons.Count && i < 5; i++)
            {
                if (beacons[i].isWifiAp) continue;
                string rssiTxt = TryGetSmoothedRssi(i, out float smRssi) ? $"{smRssi:0}dBm" : "--";
                string spotTxt = beacons[i].anchor != null
                    ? beacons[i].anchor.name.Replace("BLE_Spot_", "")
                    : "Off";
                GUILayout.BeginHorizontal();
                GUILayout.Label($"{beacons[i].advertisedName} ({rssiTxt})", GUILayout.Width(150));
                if (GUILayout.Button(spotTxt, GUILayout.Width(95)))
                    CycleBeaconSpot(i);
                if (beacons[i].anchor != null && GUILayout.Button("Snap", GUILayout.Width(55)))
                    ForceSnapToSpot(i);
                GUILayout.EndHorizontal();
            }
        }
        GUILayout.EndArea();
    }

    private void CycleBeaconSpot(int index)
    {
        if (index < 0 || index >= beacons.Count || miguel1FSpots.Count == 0) return;
        BeaconEntry entry = beacons[index];
        int current = miguel1FSpots.IndexOf(entry.anchor);
        int next = current + 1;
        if (next >= miguel1FSpots.Count) next = -1;
        entry.anchor = next >= 0 ? miguel1FSpots[next] : null;
        beacons[index] = entry;
        PlayerPrefs.SetInt(SpotOverridePrefPrefix + entry.advertisedName, next);
        PlayerPrefs.Save();

        if (index < states.Length)
        {
            states[index].tracking = false;
            states[index].armed = true;
            if (entry.anchor == null)
            {
                states[index].samples.Clear();
                states[index].smoothed = float.NaN;
            }
        }
        if (entry.anchor == null)
        {
            if (candidate == index) candidate = -1;
            if (lastSnappedIndex == index) lastSnappedIndex = -1;
        }
    }

    private void ForceSnapToSpot(int index)
    {
        if (index < 0 || index >= beacons.Count || beacons[index].anchor == null) return;
        if (index < states.Length)
        {
            states[index].peak = snapRssiThreshold;
            states[index].peakTime = Time.time;
        }
        Fire(index, Time.time, allowWalkCompensation: false);
    }
}
