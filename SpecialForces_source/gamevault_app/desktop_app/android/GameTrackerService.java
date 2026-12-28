package com.gamevault.companion;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.app.Service;
import android.app.usage.UsageEvents;
import android.app.usage.UsageStatsManager;
import android.content.Context;
import android.content.Intent;
import android.content.SharedPreferences;
import android.content.pm.ApplicationInfo;
import android.content.pm.PackageManager;
import android.os.Build;
import android.os.IBinder;

import org.json.JSONArray;
import org.json.JSONObject;

import java.io.OutputStream;
import java.net.HttpURLConnection;
import java.net.URL;
import java.nio.charset.StandardCharsets;
import java.text.SimpleDateFormat;
import java.util.Date;
import java.util.HashMap;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.concurrent.atomic.AtomicBoolean;

public class GameTrackerService extends Service {
    private static final String CH_ID = "gamevault_monitor";
    private final AtomicBoolean running = new AtomicBoolean(false);
    private Thread worker;

    private final Map<String, String> installedGames = new HashMap<>();
    private String activePkg = null;
    private String activeTitle = null;
    private long activeStartMs = 0;
    private long lastScanMs = 0;
    private long lastIdleHbMs = 0;

    @Override
    public void onCreate() {
        super.onCreate();
        createNotificationChannel();
        startForeground(1001, buildNotification("Monitoring mobile games in background"));
        if (running.compareAndSet(false, true)) {
            worker = new Thread(this::loop);
            worker.start();
        }
    }

    @Override
    public int onStartCommand(Intent intent, int flags, int startId) {
        return START_STICKY;
    }

    @Override
    public void onDestroy() {
        running.set(false);
        super.onDestroy();
    }

    @Override
    public IBinder onBind(Intent intent) {
        return null;
    }

    private void createNotificationChannel() {
        if (Build.VERSION.SDK_INT >= 26) {
            NotificationChannel ch = new NotificationChannel(CH_ID, "GameVault Background Monitor", NotificationManager.IMPORTANCE_LOW);
            NotificationManager nm = (NotificationManager) getSystemService(Context.NOTIFICATION_SERVICE);
            if (nm != null) nm.createNotificationChannel(ch);
        }
    }

    private Notification buildNotification(String text) {
        Intent open = new Intent(this, MainActivity.class);
        PendingIntent pi = PendingIntent.getActivity(this, 0, open, PendingIntent.FLAG_IMMUTABLE);
        Notification.Builder b = Build.VERSION.SDK_INT >= 26
            ? new Notification.Builder(this, CH_ID)
            : new Notification.Builder(this);
        return b.setContentTitle("GameVault Companion")
            .setContentText(text)
            .setSmallIcon(android.R.drawable.ic_media_play)
            .setContentIntent(pi)
            .setOngoing(true)
            .build();
    }

    private JSONObject buildSpecs() {
        JSONObject specs = new JSONObject();
        try {
            String model = (Build.MANUFACTURER + " " + Build.MODEL).trim();
            if (model.length() > 60) model = model.substring(0, 60);
            specs.put("rig_name", model);
            specs.put("cpu_model", Build.HARDWARE + " (" + Runtime.getRuntime().availableProcessors() + " cores)");
            specs.put("gpu_model", "Android Adreno / Mali GPU");
            specs.put("driver_version", "Android " + Build.VERSION.RELEASE);
            specs.put("ram_gb", 8);
            JSONArray res = new JSONArray();
            res.put("1080p");
            specs.put("resolutions", res);
        } catch (Exception ignored) {}
        return specs;
    }

    private void scanInstalledGames(String key) {
        installedGames.clear();
        PackageManager pm = getPackageManager();
        List<ApplicationInfo> apps = pm.getInstalledApplications(PackageManager.GET_META_DATA);
        JSONArray arr = new JSONArray();
        for (ApplicationInfo ai : apps) {
            if (ai.packageName.equals(getPackageName())) continue;
            boolean isGame = (ai.flags & ApplicationInfo.FLAG_IS_GAME) != 0;
            if (!isGame && Build.VERSION.SDK_INT >= 26) {
                isGame = (ai.category == ApplicationInfo.CATEGORY_GAME);
            }
            if (!isGame) continue;
            String title = pm.getApplicationLabel(ai).toString().trim();
            if (title.isEmpty()) continue;
            installedGames.put(ai.packageName, title);
            try {
                JSONObject item = new JSONObject();
                item.put("title", title);
                item.put("storefront", "Google Play");
                item.put("exe_name", ai.packageName);
                item.put("install_dir", ai.sourceDir != null ? ai.sourceDir : "");
                arr.put(item);
            } catch (Exception ignored) {}
        }
        try {
            JSONObject specs = buildSpecs();
            postJson("/api/agent/register-rig", key, specs);
            JSONObject body = new JSONObject();
            body.put("rig_name", specs.optString("rig_name", "Android"));
            body.put("games", arr);
            postJson("/api/agent/installed-games", key, body);
        } catch (Exception ignored) {}
        lastScanMs = System.currentTimeMillis();
    }

    private String detectForegroundPackage() {
        try {
            UsageStatsManager usm = (UsageStatsManager) getSystemService(Context.USAGE_STATS_SERVICE);
            if (usm == null) return null;
            long now = System.currentTimeMillis();
            UsageEvents events = usm.queryEvents(now - 10000, now);
            UsageEvents.Event ev = new UsageEvents.Event();
            String lastPkg = null;
            long lastTs = 0;
            while (events.hasNextEvent()) {
                events.getNextEvent(ev);
                if (ev.getEventType() == UsageEvents.Event.MOVE_TO_FOREGROUND && ev.getTimeStamp() >= lastTs) {
                    lastTs = ev.getTimeStamp();
                    lastPkg = ev.getPackageName();
                }
            }
            return lastPkg;
        } catch (Exception e) {
            return null;
        }
    }

    private void loop() {
        SimpleDateFormat iso = new SimpleDateFormat("yyyy-MM-dd'T'HH:mm:ss", Locale.US);
        while (running.get()) {
            try {
                SharedPreferences prefs = getSharedPreferences("gv_prefs", MODE_PRIVATE);
                String key = prefs.getString("agent_key", "");
                String user = prefs.getString("user_name", "Player");
                if (key.isEmpty()) {
                    Thread.sleep(3000);
                    continue;
                }
                long now = System.currentTimeMillis();
                if (now - lastScanMs >= 60000 || lastScanMs == 0) {
                    scanInstalledGames(key);
                }

                String fg = detectForegroundPackage();
                String fgTitle = fg != null ? installedGames.get(fg) : null;

                if (activePkg != null && (fg != null && !fg.equals(activePkg))) {
                    // Flush closed game session
                    flushSession(key, user, activeTitle, activePkg, activeStartMs, now, iso);
                    activePkg = null;
                    activeTitle = null;
                }

                if (fgTitle != null) {
                    boolean isNew = (activePkg == null);
                    if (isNew) {
                        activePkg = fg;
                        activeTitle = fgTitle;
                        activeStartMs = now;
                    }
                    JSONObject specs = buildSpecs();
                    JSONObject game = new JSONObject();
                    game.put("title", activeTitle);
                    game.put("storefront", "Google Play");
                    JSONObject sess = new JSONObject();
                    sess.put("open_now", isNew);
                    sess.put("pid", 1);
                    sess.put("process_name", activePkg);
                    sess.put("game", game);
                    sess.put("game_version", "1.0");
                    sess.put("driver_version", specs.optString("driver_version", "Android"));
                    sess.put("graphics_preset", "High");
                    sess.put("player_name", user);
                    sess.put("start_time", iso.format(new Date(activeStartMs)));
                    sess.put("end_time", iso.format(new Date(Math.max(now, activeStartMs + 1000))));
                    sess.put("elapsed_sec", (now - activeStartMs) / 1000.0);
                    sess.put("live_fps", 0.0);
                    sess.put("live_cpu", 0.0);
                    sess.put("live_gpu", 0.0);
                    sess.put("live_vram", 0);
                    sess.put("avg_fps", 0.0);
                    sess.put("avg_cpu", 0.0);
                    sess.put("avg_gpu", 0.0);
                    sess.put("peak_vram", 0);

                    JSONObject hb = new JSONObject();
                    hb.put("rig_name", specs.optString("rig_name", "Android"));
                    hb.put("specs", specs);
                    hb.put("active_session", sess);
                    postJson("/api/agent/heartbeat", key, hb);
                } else if (now - lastIdleHbMs >= 5000) {
                    JSONObject specs = buildSpecs();
                    JSONObject hb = new JSONObject();
                    hb.put("rig_name", specs.optString("rig_name", "Android"));
                    hb.put("specs", specs);
                    hb.put("active_session", JSONObject.NULL);
                    postJson("/api/agent/heartbeat", key, hb);
                    lastIdleHbMs = now;
                }
                Thread.sleep(2000);
            } catch (Exception ignored) {
                try { Thread.sleep(3000); } catch (InterruptedException ie) { break; }
            }
        }
    }

    private void flushSession(String key, String user, String title, String pkg, long startMs, long endMs, SimpleDateFormat iso) {
        try {
            JSONObject specs = buildSpecs();
            JSONObject game = new JSONObject();
            game.put("title", title);
            game.put("storefront", "Google Play");
            JSONObject body = new JSONObject();
            body.put("rig_name", specs.optString("rig_name", "Android"));
            body.put("rig", specs);
            body.put("process_name", pkg);
            body.put("game", game);
            body.put("game_version", "1.0");
            body.put("driver_version", specs.optString("driver_version", "Android"));
            body.put("graphics_preset", "High");
            body.put("player_name", user);
            body.put("start_time", iso.format(new Date(startMs)));
            body.put("end_time", iso.format(new Date(Math.max(endMs, startMs + 1000))));
            body.put("avg_fps", 0.0);
            body.put("avg_cpu", 0.0);
            body.put("avg_gpu", 0.0);
            body.put("peak_vram", 0);
            postJson("/api/agent/session", key, body);
        } catch (Exception ignored) {}
    }

    private void postJson(String path, String key, JSONObject body) {
        try {
            URL u = new URL(MainActivity.SERVER_URL + path);
            HttpURLConnection conn = (HttpURLConnection) u.openConnection();
            conn.setRequestMethod("POST");
            conn.setRequestProperty("Content-Type", "application/json");
            conn.setRequestProperty("X-GV-Agent-Key", key);
            conn.setDoOutput(true);
            conn.setConnectTimeout(8000);
            conn.setReadTimeout(8000);
            byte[] out = body.toString().getBytes(StandardCharsets.UTF_8);
            try (OutputStream os = conn.getOutputStream()) {
                os.write(out);
            }
            conn.getResponseCode();
            conn.disconnect();
        } catch (Exception ignored) {}
    }
}
