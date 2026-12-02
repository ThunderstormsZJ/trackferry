package com.trackferry.app

import android.annotation.SuppressLint
import android.content.Intent
import android.graphics.Color
import android.os.Bundle
import android.view.ViewGroup
import android.view.WindowInsets
import android.webkit.WebChromeClient
import android.webkit.WebResourceRequest
import android.webkit.WebSettings
import android.webkit.WebView
import android.webkit.WebViewClient
import android.widget.FrameLayout
import androidx.activity.OnBackPressedCallback
import androidx.appcompat.app.AppCompatActivity

/**
 * 网页那一层，没有任何工具栏：地址栏、刷新按钮、标题条一概没有，剩下的只有页面本身。
 *
 * 引擎是系统里的 Chrome WebView —— 与主屏上的 PWA 同一个内核，页面里用到的
 * `navigator.mediaSession` 也照样生效，所以锁屏与通知栏的播放控制不需要再搭一层桥。
 *
 * 页面顶部留出状态栏的高度：WebView 不提供 CSS 的 safe-area 值，不留的话内容会顶到
 * 时钟底下。
 */
class WebActivity : AppCompatActivity() {

    companion object {
        const val EXTRA_BASE = "base"

        /** 关掉所有 backdrop-filter；上游本来就为"减少透明度"写过同样的降级。 */
        private val FAST_PAINT = """
            (function () {
              if (document.getElementById('tf-fast')) return;
              var s = document.createElement('style');
              s.id = 'tf-fast';
              s.textContent = '*{-webkit-backdrop-filter:none!important;backdrop-filter:none!important}';
              document.head.appendChild(s);
            })();
        """.trimIndent()
    }

    private lateinit var web: WebView
    private var host: String = ""

    @SuppressLint("SetJavaScriptEnabled")
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        val base = intent.getStringExtra(EXTRA_BASE) ?: Server.get(this)
        if (base == null) {
            startActivity(Intent(this, ConnectActivity::class.java))
            finish()
            return
        }
        host = base

        web = WebView(this).apply {
            setBackgroundColor(Color.BLACK)
            settings.apply {
                javaScriptEnabled = true
                domStorageEnabled = true
                databaseEnabled = true
                // 自己家的页面要能直接起播，不必先点一下。
                mediaPlaybackRequiresUserGesture = false
                cacheMode = WebSettings.LOAD_DEFAULT
                useWideViewPort = true
                mixedContentMode = WebSettings.MIXED_CONTENT_COMPATIBILITY_MODE
            }
            // 站内的跳转由页面自己接管；外站链接仍在本窗口打开，避免跳出应用。
            webViewClient = object : WebViewClient() {
                override fun shouldOverrideUrlLoading(view: WebView, request: WebResourceRequest): Boolean {
                    val url = request.url.toString()
                    return !url.startsWith("http://") && !url.startsWith("https://")
                }

                override fun onPageFinished(view: WebView, url: String) {
                    // 毛玻璃（backdrop-filter）在 WebView 里没有 Chrome 那样的合成优化，
                    // 一层层叠上去就是掉帧的来源。只关模糊、保留原本的半透明底色，
                    // 看着几乎一样，但滚动立刻顺了。
                    view.evaluateJavascript(FAST_PAINT, null)
                }
            }
            webChromeClient = WebChromeClient()
        }

        // 铺满整个窗口，不额外留边：页面的排版按自己的视口算，
        // 从哪里开始、底部留多少，交给 CSS 决定。
        setContentView(web)

        web.loadUrl(Server.page(base).toString())

        // 返回键先退网页历史，退到底才离开应用。
        onBackPressedDispatcher.addCallback(this, object : OnBackPressedCallback(true) {
            override fun handleOnBackPressed() {
                if (web.canGoBack()) web.goBack() else finish()
            }
        })
    }

    private fun statusBarHeight(): Int {
        val bars = window.decorView.rootWindowInsets?.getInsets(WindowInsets.Type.statusBars())
        return bars?.top ?: resources.getDimensionPixelSize(
            resources.getIdentifier("status_bar_height", "dimen", "android").takeIf { it != 0 } ?: 0
        )
    }

    override fun onStart() {
        super.onStart()
        // 回到前台不再需要保活：系统不会在前台掐断声音。
        KeepAliveService.stop(this)
    }

    override fun onStop() {
        // 切到后台时把它交给前台服务，否则手机会在几十秒后断掉声音。
        KeepAliveService.start(this)
        super.onStop()
    }

    override fun onDestroy() {
        KeepAliveService.stop(this)
        web.destroy()
        super.onDestroy()
    }
}
