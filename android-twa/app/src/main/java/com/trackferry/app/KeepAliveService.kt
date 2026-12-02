package com.trackferry.app

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.Service
import android.content.Context
import android.content.Intent
import android.os.Build
import android.os.IBinder
import androidx.core.app.NotificationCompat

/**
 * 页面切到后台时把它保住的轻量服务。
 *
 * WebView 里的声音在没有前台服务时会被系统在几十秒内断掉，而听歌恰恰要一直放。
 * 通知由页面自己的 MediaSession 发出（它已经在用了），这一条只是告诉系统「这个应用
 * 还在前台干活」，不抢媒体通知的位置。
 */
class KeepAliveService : Service() {

    companion object {
        private const val CHANNEL = "trackferry-run"
        private const val ID = 41

        fun start(context: Context) {
            val intent = Intent(context, KeepAliveService::class.java)
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) context.startForegroundService(intent)
            else context.startService(intent)
        }

        fun stop(context: Context) {
            context.stopService(Intent(context, KeepAliveService::class.java))
        }
    }

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            val mgr = getSystemService(NotificationManager::class.java)
            if (mgr.getNotificationChannel(CHANNEL) == null) {
                mgr.createNotificationChannel(
                    NotificationChannel(CHANNEL, getString(R.string.keep_alive_channel), NotificationManager.IMPORTANCE_MIN)
                        .apply { setShowBadge(false) }
                )
            }
        }
        val n: Notification = NotificationCompat.Builder(this, CHANNEL)
            .setSmallIcon(R.drawable.trackferry_icon)
            .setContentTitle(getString(R.string.keep_alive_title))
            .setPriority(NotificationCompat.PRIORITY_MIN)
            .setOngoing(true)
            .setSilent(true)
            .build()
        startForeground(ID, n)
        return START_NOT_STICKY
    }
}
