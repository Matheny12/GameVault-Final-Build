package com.gamevault.companion;

import android.Manifest;
import android.app.Activity;
import android.app.AlertDialog;
import android.app.AppOpsManager;
import android.content.Context;
import android.content.Intent;
import android.content.SharedPreferences;
import android.content.pm.PackageManager;
import android.graphics.Color;
import android.net.Uri;
import android.os.Build;
import android.os.Bundle;
import android.os.Process;
import android.provider.Settings;
import android.webkit.CookieManager;
import android.webkit.WebChromeClient;
import android.webkit.WebResourceRequest;
import android.webkit.WebSettings;
import android.webkit.WebView;
import android.webkit.WebViewClient;

import org.json.JSONObject;

import java.io.BufferedReader;
import java.io.InputStreamReader;
import java.net.HttpURLConnection;
import java.net.URL;

public class MainActivity extends Activity {
    public static final String SERVER_URL = "https://gamevault-tyler.vercel.app";
    private WebView webView;
    private boolean promptedUsage = false;

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        getWindow().setStatusBarColor(Color.parseColor("#0b1020"));
        getWindow().setNavigationBarColor(Color.parseColor("#0b1020"));

        webView = new WebView(this);
        webView.setBackgroundColor(Color.parseColor("#0b1020"));
        WebSettings ws = webView.getSettings();
        ws.setJavaScriptEnabled(true);
        ws.setDomStorageEnabled(true);
        ws.setDatabaseEnabled(true);

        CookieManager.getInstance().setAcceptCookie(true);
        CookieManager.getInstance().setAcceptThirdPartyCookies(webView, true);

        webView.setWebChromeClient(new WebChromeClient());
        webView.setWebViewClient(new WebViewClient() {
            @Override
            public boolean shouldOverrideUrlLoading(WebView view, WebResourceRequest request) {
                Uri uri = request.getUrl();
                if (uri != null && uri.getHost() != null && uri.getHost().contains("vercel.app")) {
                    return false;
                }
                if (uri != null) {
                    startActivity(new Intent(Intent.ACTION_VIEW, uri));
                    return true;
                }
                return false;
            }

            @Override
            public void onPageFinished(WebView view, String url) {
                super.onPageFinished(view, url);
                syncAgentKeyFromCookie();
            }
        });

        setContentView(webView);
        webView.loadUrl(SERVER_URL);

        requestRuntimePermissions();
        startTrackerIfReady();
    }

    @Override
    protected void onResume() {
        super.onResume();
        syncAgentKeyFromCookie();
        startTrackerIfReady();
    }

    private void requestRuntimePermissions() {
        if (Build.VERSION.SDK_INT >= 33) {
            if (checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED) {
                requestPermissions(new String[]{Manifest.permission.POST_NOTIFICATIONS}, 101);
            }
        }
        if (!hasUsageStatsPermission() && !promptedUsage) {
            promptedUsage = true;
            new AlertDialog.Builder(this)
                .setTitle("Enable Mobile Game Tracking")
                .setMessage("To automatically detect when you launch games on your Android phone, grant Usage Access to GameVault.")
                .setPositiveButton("Open Settings", (d, w) -> {
                    try {
                        startActivity(new Intent(Settings.ACTION_USAGE_ACCESS_SETTINGS));
                    } catch (Exception ignored) {}
                })
                .setNegativeButton("Later", null)
                .show();
        }
    }

    private boolean hasUsageStatsPermission() {
        try {
            AppOpsManager appOps = (AppOpsManager) getSystemService(Context.APP_OPS_SERVICE);
            int mode = appOps.checkOpNoThrow(AppOpsManager.OPSTR_GET_USAGE_STATS, Process.myUid(), getPackageName());
            return mode == AppOpsManager.MODE_ALLOWED;
        } catch (Exception e) {
            return false;
        }
    }

    private void syncAgentKeyFromCookie() {
        final String cookie = CookieManager.getInstance().getCookie(SERVER_URL);
        if (cookie == null || cookie.isEmpty()) return;
        new Thread(() -> {
            try {
                URL u = new URL(SERVER_URL + "/api/agent/status");
                HttpURLConnection conn = (HttpURLConnection) u.openConnection();
                conn.setRequestMethod("GET");
                conn.setRequestProperty("Cookie", cookie);
                conn.setConnectTimeout(8000);
                conn.setReadTimeout(8000);
                if (conn.getResponseCode() == 200) {
                    BufferedReader br = new BufferedReader(new InputStreamReader(conn.getInputStream()));
                    StringBuilder sb = new StringBuilder();
                    String line;
                    while ((line = br.readLine()) != null) sb.append(line);
                    br.close();
                    JSONObject obj = new JSONObject(sb.toString());
                    String key = obj.optString("agent_key", "");
                    String user = obj.optString("user_name", "Player");
                    if (!key.isEmpty()) {
                        SharedPreferences prefs = getSharedPreferences("gv_prefs", MODE_PRIVATE);
                        prefs.edit().putString("agent_key", key).putString("user_name", user).apply();
                        runOnUiThread(this::startTrackerIfReady);
                    }
                }
            } catch (Exception ignored) {}
        }).start();
    }

    private void startTrackerIfReady() {
        SharedPreferences prefs = getSharedPreferences("gv_prefs", MODE_PRIVATE);
        String key = prefs.getString("agent_key", "");
        if (!key.isEmpty()) {
            Intent svc = new Intent(this, GameTrackerService.class);
            if (Build.VERSION.SDK_INT >= 26) startForegroundService(svc);
            else startService(svc);
        }
    }

    @Override
    public void onBackPressed() {
        if (webView != null && webView.canGoBack()) webView.goBack();
        else super.onBackPressed();
    }
}
