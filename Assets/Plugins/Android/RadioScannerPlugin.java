import android.annotation.SuppressLint;
import android.app.Activity;
import android.bluetooth.BluetoothAdapter;
import android.bluetooth.BluetoothManager;
import android.bluetooth.le.BluetoothLeScanner;
import android.bluetooth.le.ScanCallback;
import android.bluetooth.le.ScanFilter;
import android.bluetooth.le.ScanResult;
import android.bluetooth.le.ScanSettings;
import android.content.BroadcastReceiver;
import android.content.Context;
import android.content.Intent;
import android.content.IntentFilter;
import android.location.LocationManager;
import android.net.wifi.WifiManager;
import android.os.Build;
import android.os.Handler;
import android.os.Looper;
import android.os.ParcelUuid;

import org.json.JSONArray;
import org.json.JSONObject;

import java.util.ArrayList;
import java.util.HashMap;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.UUID;

/**
 * Wi-Fi + BLE scanner for the AR Campus Guide thesis (free, no third-party plugin).
 * Called from Unity through AndroidJavaObject("RadioScannerPlugin", activity).
 * Default package on purpose, so Unity compiles it straight from Assets/Plugins/Android.
 */
@SuppressWarnings("deprecation")
public class RadioScannerPlugin {
    private static final int MAX_BLE_BUFFER = 6000;

    private final Context ctx;
    private final WifiManager wifi;
    private final Handler handler = new Handler(Looper.getMainLooper());
    private final Object lock = new Object();
    private final ArrayList<JSONObject> wifiScans = new ArrayList<>();
    private final ArrayList<JSONObject> bleAdvs = new ArrayList<>();
    private final Map<String, String> knownNames = new HashMap<>();
    private final java.util.Set<String> trustedAddresses = new java.util.HashSet<>();

    private BroadcastReceiver wifiReceiver;
    private BluetoothLeScanner bleScanner;
    private ScanCallback bleCallback;
    private volatile boolean running;
    private volatile int wifiIntervalMs = 2000;
    private volatile String[] blePrefixes = new String[0];
    private volatile UUID serviceUuid = null;   // when set, Android filters scan results by this advertised service
    private long lastWifiTs = 0;
    private volatile int scanRequests = 0;
    private volatile int scanRejected = 0;
    private volatile String lastError = "";

    public RadioScannerPlugin(Activity activity) {
        ctx = activity.getApplicationContext();
        wifi = (WifiManager) ctx.getSystemService(Context.WIFI_SERVICE);
    }

    /** Old signature, kept so older Unity code still works (name filter only). */
    public String start(int wifiScanIntervalMs, String bleNamePrefix) {
        return start(wifiScanIntervalMs, bleNamePrefix, "");
    }

    /**
     * Returns "ok", or a comma-separated list of problems (e.g. "ble_off,wifi_off,bad_uuid").
     * bleServiceUuid: optional. If valid, only packets advertising that service are reported
     * (names may then be empty on some packets; Unity matches those by address).
     */
    @SuppressLint("MissingPermission")
    public String start(int wifiScanIntervalMs, String bleNamePrefix, String bleServiceUuid) {
        if (running) return "ok";
        wifiIntervalMs = Math.max(500, wifiScanIntervalMs);
        ArrayList<String> prefixes = new ArrayList<>();
        if (bleNamePrefix != null) {
            for (String p : bleNamePrefix.split("[,;|]")) {
                String trimmed = p.trim();
                if (trimmed.length() > 0) prefixes.add(trimmed.toUpperCase(Locale.ROOT));
            }
        }
        blePrefixes = prefixes.toArray(new String[0]);
        ArrayList<String> problems = new ArrayList<>();
        synchronized (lock) {
            trustedAddresses.clear();
            lastError = "";
        }
        scanRequests = 0;
        scanRejected = 0;
        running = true;

        try {
            LocationManager lm = (LocationManager) ctx.getSystemService(Context.LOCATION_SERVICE);
            if (lm != null && Build.VERSION.SDK_INT >= 28 && !lm.isLocationEnabled()) {
                problems.add("location_off");
            }
        } catch (Exception ignored) {}

        serviceUuid = null;
        if (bleServiceUuid != null && bleServiceUuid.trim().length() > 0) {
            try { serviceUuid = UUID.fromString(bleServiceUuid.trim()); }
            catch (Exception e) { lastError = "bad_uuid:" + e.getMessage(); problems.add("bad_uuid"); }
        }

        // ---- Wi-Fi ----
        if (wifi == null || !wifi.isWifiEnabled()) {
            problems.add("wifi_off");
        }
        if (wifi != null) {
            wifiReceiver = new BroadcastReceiver() {
                @Override public void onReceive(Context c, Intent i) { handleWifiResults(); }
            };
            IntentFilter f = new IntentFilter(WifiManager.SCAN_RESULTS_AVAILABLE_ACTION);
            try {
                if (Build.VERSION.SDK_INT >= 33) {
                    ctx.registerReceiver(wifiReceiver, f, Context.RECEIVER_NOT_EXPORTED);
                } else {
                    ctx.registerReceiver(wifiReceiver, f);
                }
            } catch (Exception e) { lastError = "wifi_receiver:" + e.getMessage(); problems.add("wifi_receiver"); }
            handler.post(scanLoop);
        }

        // ---- BLE ----
        try {
            BluetoothManager bm = (BluetoothManager) ctx.getSystemService(Context.BLUETOOTH_SERVICE);
            BluetoothAdapter ad = bm != null ? bm.getAdapter() : null;
            if (ad == null || !ad.isEnabled()) {
                problems.add("ble_off");
            } else {
                bleScanner = ad.getBluetoothLeScanner();
                if (bleScanner == null) {
                    problems.add("ble_scanner_null");
                } else {
                    ScanSettings s = new ScanSettings.Builder()
                            .setScanMode(ScanSettings.SCAN_MODE_LOW_LATENCY).build();
                    bleCallback = new ScanCallback() {
                        @Override public void onScanResult(int type, ScanResult r) { handleBle(r); }
                        @Override public void onBatchScanResults(List<ScanResult> list) { for (ScanResult r : list) handleBle(r); }
                        @Override public void onScanFailed(int code) { lastError = "ble_scan_failed_" + code; }
                    };
                    List<ScanFilter> filters = new ArrayList<>();
                    // Use an unfiltered foreground ScanFilter and filter in handleBle so devices
                    // splitting SERVICE_UUID vs LocalName across ADV_IND / SCAN_RSP are never dropped.
                    filters.add(new ScanFilter.Builder().build());
                    bleScanner.startScan(filters, s, bleCallback);
                }
            }
        } catch (Exception e) { lastError = "ble_start:" + e.getMessage(); problems.add("ble_error"); }

        if (problems.isEmpty()) return "ok";
        StringBuilder sb = new StringBuilder();
        for (int i = 0; i < problems.size(); i++) { if (i > 0) sb.append(','); sb.append(problems.get(i)); }
        return sb.toString();
    }

    @SuppressLint("MissingPermission")
    public void stop() {
        running = false;
        handler.removeCallbacks(scanLoop);
        try { if (wifiReceiver != null) ctx.unregisterReceiver(wifiReceiver); } catch (Exception ignored) {}
        wifiReceiver = null;
        try { if (bleScanner != null && bleCallback != null) bleScanner.stopScan(bleCallback); } catch (Exception ignored) {}
        bleScanner = null;
        bleCallback = null;
    }

    /** Returns everything collected since the last call as JSON, then clears the buffers. */
    public String drain() {
        JSONObject root = new JSONObject();
        JSONArray ws = new JSONArray();
        JSONArray bs = new JSONArray();
        String err;
        synchronized (lock) {
            for (JSONObject o : wifiScans) ws.put(o);
            for (JSONObject o : bleAdvs) bs.put(o);
            wifiScans.clear();
            bleAdvs.clear();
            err = lastError;
            lastError = "";
        }
        try {
            root.put("wifiScans", ws);
            root.put("ble", bs);
            root.put("scanRequests", scanRequests);
            root.put("scanRejected", scanRejected);
            root.put("lastError", err);
        } catch (Exception ignored) {}
        return root.toString();
    }

    private final Runnable scanLoop = new Runnable() {
        @Override public void run() {
            if (!running) return;
            scanRequests++;
            boolean ok = false;
            try { ok = wifi.startScan(); } catch (Exception e) { lastError = "startScan:" + e.getMessage(); }
            if (!ok) scanRejected++;   // rejected = Android throttling (4 scans / 2 min in foreground)
            handler.postDelayed(this, wifiIntervalMs);
        }
    };

    @SuppressLint("MissingPermission")
    private void handleWifiResults() {
        try {
            List<android.net.wifi.ScanResult> results = wifi.getScanResults();
            if (results == null || results.isEmpty()) return;
            long maxTs = 0;
            for (android.net.wifi.ScanResult r : results) maxTs = Math.max(maxTs, r.timestamp);
            if (maxTs <= lastWifiTs) return;          // cached results from an earlier scan
            lastWifiTs = maxTs;

            JSONArray aps = new JSONArray();
            for (android.net.wifi.ScanResult r : results) {
                JSONObject ap = new JSONObject();
                ap.put("b", r.BSSID);
                ap.put("s", r.SSID);
                ap.put("r", r.level);
                ap.put("f", r.frequency);
                aps.put(ap);
            }
            JSONObject scan = new JSONObject();
            scan.put("t", System.currentTimeMillis());
            scan.put("aps", aps);
            synchronized (lock) { wifiScans.add(scan); }
        } catch (Exception e) { lastError = "wifi_results:" + e.getMessage(); }
    }

    @SuppressLint("MissingPermission")
    private void handleBle(ScanResult r) {
        try {
            String addr = r.getDevice() != null ? r.getDevice().getAddress() : "";
            String name = r.getScanRecord() != null ? r.getScanRecord().getDeviceName() : null;

            boolean uuidMatched = false;
            if (serviceUuid != null && r.getScanRecord() != null && r.getScanRecord().getServiceUuids() != null) {
                for (ParcelUuid pu : r.getScanRecord().getServiceUuids()) {
                    if (pu != null && serviceUuid.equals(pu.getUuid())) {
                        uuidMatched = true;
                        break;
                    }
                }
            }

            boolean addrTrusted = false;
            synchronized (lock) {
                if ((name == null || name.length() == 0) && addr != null && addr.length() > 0) {
                    name = knownNames.get(addr);
                }
                addrTrusted = addr != null && trustedAddresses.contains(addr);
            }

            // Avoid Binder IPC per ambient BLE packet: only ask BluetoothDevice.getName()
            // when the device is already vouched for by our UUID or trusted cache.
            if ((name == null || name.length() == 0) && (uuidMatched || addrTrusted) && r.getDevice() != null) {
                try { name = r.getDevice().getName(); } catch (Exception ignored) {}
            }

            boolean prefixMatched = false;
            if (blePrefixes.length > 0 && name != null && name.length() > 0) {
                String upper = name.toUpperCase(Locale.ROOT);
                for (String p : blePrefixes) {
                    if (upper.startsWith(p)) {
                        prefixMatched = true;
                        break;
                    }
                }
            }

            if ((serviceUuid != null || blePrefixes.length > 0) && !uuidMatched && !prefixMatched && !addrTrusted) {
                return;
            }

            synchronized (lock) {
                if (addr != null && addr.length() > 0) {
                    trustedAddresses.add(addr);
                    if (name != null && name.length() > 0 && (knownNames.containsKey(addr) || knownNames.size() < 512)) {
                        knownNames.put(addr, name);
                    }
                }
            }
            JSONObject o = new JSONObject();
            o.put("t", System.currentTimeMillis());
            o.put("a", addr == null ? "" : addr);
            o.put("n", name == null ? "" : name);
            o.put("r", r.getRssi());
            synchronized (lock) { if (bleAdvs.size() < MAX_BLE_BUFFER) bleAdvs.add(o); }
        } catch (Exception e) { lastError = "ble_result:" + e.getMessage(); }
    }
}
