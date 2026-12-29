package ca.pkay.rcloneexplorer.Services

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.net.ConnectivityManager
import android.net.Network
import android.net.NetworkCapabilities
import android.net.NetworkRequest
import android.os.Build
import android.os.IBinder
import androidx.core.app.NotificationCompat
import androidx.core.content.ContextCompat
import ca.pkay.rcloneexplorer.Activities.MainActivity
import ca.pkay.rcloneexplorer.Database.DatabaseHandler
import ca.pkay.rcloneexplorer.Items.RemoteItem
import ca.pkay.rcloneexplorer.Items.SyncDirectionObject
import ca.pkay.rcloneexplorer.Items.Task
import ca.pkay.rcloneexplorer.R
import ca.pkay.rcloneexplorer.Rclone
import ca.pkay.rcloneexplorer.util.FLog
import ca.pkay.rcloneexplorer.util.PermissionManager
import ca.pkay.rcloneexplorer.util.SyncLog
import ca.pkay.rcloneexplorer.util.WifiConnectivitiyUtil
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import java.io.BufferedReader
import java.io.File
import java.io.InputStreamReader
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.CopyOnWriteArraySet

class RealtimeSyncService : Service() {

    enum class SyncState {
        IDLE, SYNCING, PENDING, OFFLINE, ERROR
    }

    data class TaskStatus(
        val state: SyncState = SyncState.IDLE,
        val lastSyncTimestamp: Long = 0L,
        val message: String = ""
    )

    interface StatusListener {
        fun onStatusChanged()
    }

    private val serviceScope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private val watchers = ConcurrentHashMap<Long, RecursiveFileObserver>()
    private val debounceJobs = ConcurrentHashMap<Long, Job>()
    private val dbLock = Any()
    private var connectivityManager: ConnectivityManager? = null
    private var networkCallback: ConnectivityManager.NetworkCallback? = null
    private lateinit var dbHandler: DatabaseHandler
    private lateinit var rclone: Rclone

    private inline fun <T> withDb(block: (DatabaseHandler) -> T): T {
        return synchronized(dbLock) { block(dbHandler) }
    }

    companion object {
        private const val TAG = "RealtimeSyncService"
        private const val CHANNEL_ID = "auracloud_realtime_sync"
        private const val NOTIFICATION_ID = 4201
        private const val DEBOUNCE_MS = 2000L
        private const val PULL_SUPPRESS_MS = 2000L

        const val ACTION_START_OR_RELOAD = "org.auracloud.app.ACTION_REALTIME_START_OR_RELOAD"
        const val ACTION_PULL_ALL = "org.auracloud.app.ACTION_REALTIME_PULL_ALL"
        const val ACTION_SYNC_NOW = "org.auracloud.app.ACTION_REALTIME_SYNC_NOW"
        const val EXTRA_TASK_ID = "task_id"

        private val taskMutexes = ConcurrentHashMap<Long, Mutex>()
        private val taskStatuses = ConcurrentHashMap<Long, TaskStatus>()
        private val listeners = CopyOnWriteArraySet<StatusListener>()

        @JvmStatic
        fun getTaskMutex(taskId: Long): Mutex {
            return taskMutexes.getOrPut(taskId) { Mutex() }
        }

        @JvmStatic
        fun getStatus(taskId: Long): TaskStatus {
            return taskStatuses[taskId] ?: TaskStatus()
        }

        @JvmStatic
        fun updateStatus(taskId: Long, state: SyncState, lastSyncTimestamp: Long? = null, message: String = "") {
            val prev = taskStatuses[taskId] ?: TaskStatus()
            val updated = TaskStatus(
                state = state,
                lastSyncTimestamp = lastSyncTimestamp ?: prev.lastSyncTimestamp,
                message = message
            )
            taskStatuses[taskId] = updated
            for (listener in listeners) {
                listener.onStatusChanged()
            }
        }

        @JvmStatic
        fun addListener(listener: StatusListener) {
            listeners.add(listener)
        }

        @JvmStatic
        fun removeListener(listener: StatusListener) {
            listeners.remove(listener)
        }

        @JvmStatic
        fun syncServiceState(context: Context) {
            val appCtx = context.applicationContext
            val db = DatabaseHandler(appCtx)
            val hasRealtimeTasks = db.allTasks.any { it.realtimeEnabled }
            val intent = Intent(appCtx, RealtimeSyncService::class.java).apply {
                action = ACTION_START_OR_RELOAD
            }
            if (hasRealtimeTasks) {
                if (PermissionManager(appCtx).grantedStorage()) {
                    try {
                        ContextCompat.startForegroundService(appCtx, intent)
                    } catch (e: Exception) {
                        FLog.e(TAG, "Failed to start RealtimeSyncService: ${e.message}")
                    }
                }
            } else {
                appCtx.stopService(Intent(appCtx, RealtimeSyncService::class.java))
            }
        }

        @JvmStatic
        fun requestPullAll(context: Context) {
            val appCtx = context.applicationContext
            val db = DatabaseHandler(appCtx)
            if (db.allTasks.none { it.realtimeEnabled }) return
            if (!PermissionManager(appCtx).grantedStorage()) return
            val intent = Intent(appCtx, RealtimeSyncService::class.java).apply {
                action = ACTION_PULL_ALL
            }
            try {
                ContextCompat.startForegroundService(appCtx, intent)
            } catch (e: Exception) {
                FLog.e(TAG, "Failed to trigger pull all: ${e.message}")
            }
        }

        @JvmStatic
        fun syncTaskNow(context: Context, taskId: Long) {
            val appCtx = context.applicationContext
            val intent = Intent(appCtx, RealtimeSyncService::class.java).apply {
                action = ACTION_SYNC_NOW
                putExtra(EXTRA_TASK_ID, taskId)
            }
            try {
                ContextCompat.startForegroundService(appCtx, intent)
            } catch (e: Exception) {
                FLog.e(TAG, "Failed to trigger sync now: ${e.message}")
            }
        }
    }

    override fun onCreate() {
        super.onCreate()
        dbHandler = DatabaseHandler(applicationContext)
        rclone = Rclone(applicationContext)
        createNotificationChannel()
        startAsForeground(getString(R.string.realtime_notification_idle))
        registerNetworkCallback()
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        when (intent?.action) {
            ACTION_PULL_ALL -> {
                serviceScope.launch {
                    reloadWatchers()
                    triggerPullForAll()
                }
            }
            ACTION_SYNC_NOW -> {
                val taskId = intent.getLongExtra(EXTRA_TASK_ID, -1L)
                if (taskId > 0L) {
                    serviceScope.launch {
                        reloadWatchers()
                        runSync(taskId, isPull = true)
                    }
                }
            }
            else -> {
                serviceScope.launch {
                    reloadWatchers()
                }
            }
        }
        return START_STICKY
    }

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onDestroy() {
        unregisterNetworkCallback()
        debounceJobs.values.forEach { it.cancel() }
        debounceJobs.clear()
        watchers.values.forEach { it.stopWatching() }
        watchers.clear()
        serviceScope.cancel()
        super.onDestroy()
    }

    private fun reloadWatchers() {
        val activeTasks = withDb { it.allTasks.filter { t -> t.realtimeEnabled } }
        if (activeTasks.isEmpty()) {
            stopSelf()
            return
        }

        val activeIds = activeTasks.map { it.id }.toSet()
        val iterator = watchers.entries.iterator()
        while (iterator.hasNext()) {
            val entry = iterator.next()
            if (entry.key !in activeIds) {
                debounceJobs.remove(entry.key)?.cancel()
                entry.value.stopWatching()
                iterator.remove()
            }
        }

        for (task in activeTasks) {
            val currentStatus = taskStatuses[task.id]
            if (currentStatus == null) {
                val initialState = if (task.pendingLocalChanges) SyncState.PENDING else SyncState.IDLE
                updateStatus(task.id, initialState, task.lastSyncTimestamp)
            }
            if (!watchers.containsKey(task.id)) {
                startWatcherForTask(task)
            }
        }

        updateNotification(getString(R.string.realtime_notification_watching, activeTasks.size))
    }

    private fun startWatcherForTask(task: Task) {
        val rootDir = File(task.localPath)
        if (!rootDir.exists()) {
            rootDir.mkdirs()
        }
        val observer = RecursiveFileObserver(rootDir) { _, _ ->
            onLocalChange(task.id)
        }
        watchers[task.id] = observer
        observer.startWatching()
    }

    private fun onLocalChange(taskId: Long) {
        if (!isNetworkAvailable()) {
            markPendingOffline(taskId)
            return
        }
        updateStatus(taskId, SyncState.PENDING)
        debounceJobs[taskId]?.cancel()
        debounceJobs[taskId] = serviceScope.launch {
            delay(DEBOUNCE_MS)
            runSync(taskId, isPull = false)
        }
    }

    private fun triggerPullForAll() {
        val tasks = withDb { it.allTasks.filter { t -> t.realtimeEnabled } }
        if (!isNetworkAvailable()) {
            for (task in tasks) {
                val state = if (task.pendingLocalChanges) SyncState.OFFLINE else SyncState.IDLE
                updateStatus(task.id, state, task.lastSyncTimestamp)
            }
            return
        }
        for (task in tasks) {
            serviceScope.launch {
                runSync(task.id, isPull = true)
            }
        }
    }

    private fun markPendingOffline(taskId: Long) {
        serviceScope.launch {
            val task = withDb { it.getTask(taskId) } ?: return@launch
            if (!task.pendingLocalChanges) {
                task.pendingLocalChanges = true
                withDb { it.updateTask(task) }
            }
            updateStatus(taskId, SyncState.OFFLINE, task.lastSyncTimestamp)
        }
    }

    private suspend fun runSync(taskId: Long, isPull: Boolean) {
        val mutex = getTaskMutex(taskId)
        mutex.withLock {
            val task = withDb { it.getTask(taskId) } ?: return
            if (!isNetworkAvailable()) {
                if (!isPull && !task.pendingLocalChanges) {
                    task.pendingLocalChanges = true
                    withDb { it.updateTask(task) }
                }
                updateStatus(taskId, SyncState.OFFLINE, task.lastSyncTimestamp)
                updateNotification(getString(R.string.realtime_status_offline))
                return
            }

            if (task.wifionly && WifiConnectivitiyUtil.dataConnection(applicationContext) == WifiConnectivitiyUtil.Connection.METERED) {
                if (!isPull && !task.pendingLocalChanges) {
                    task.pendingLocalChanges = true
                    withDb { it.updateTask(task) }
                }
                updateStatus(taskId, SyncState.PENDING, task.lastSyncTimestamp, getString(R.string.realtime_status_waiting_wifi))
                return
            }

            val title = task.title.ifBlank { task.remotePath }
            updateStatus(taskId, SyncState.SYNCING, task.lastSyncTimestamp)
            updateNotification(getString(R.string.realtime_notification_syncing, title))

            val watcher = watchers[taskId]
            watcher?.setPulling(true)

            var exitCode = -1
            var errorText = ""
            try {
                val remoteItem = RemoteItem(task.remoteId, task.remoteType, "")
                val taskFilter = task.filterId?.let { id -> if (id > 0) withDb { db -> db.getFilter(id) } else null }
                val taskFilterList = taskFilter?.getFilters() ?: ArrayList()

                val process = rclone.sync(
                    remoteItem,
                    task.localPath,
                    task.remotePath,
                    task.direction,
                    task.md5sum,
                    taskFilterList,
                    task.deleteExcluded,
                    true
                )

                if (process != null) {
                    BufferedReader(InputStreamReader(process.errorStream)).use { reader ->
                        reader.forEachLine { line ->
                            if (line.contains("\"level\":\"error\"")) {
                                errorText = line
                            }
                        }
                    }
                    exitCode = process.waitFor()
                }
            } catch (e: Exception) {
                errorText = e.message ?: "Sync failed"
                FLog.e(TAG, "Realtime sync error for task $taskId: $errorText")
            } finally {
                watcher?.finishPull(PULL_SUPPRESS_MS)
            }

            if (exitCode == 0) {
                val now = System.currentTimeMillis()
                task.lastSyncTimestamp = now
                task.pendingLocalChanges = false
                if (task.direction == SyncDirectionObject.SYNC_BIDIRECTIONAL_INITIAL) {
                    task.direction = SyncDirectionObject.SYNC_BIDIRECTIONAL
                }
                withDb { it.updateTask(task) }
                updateStatus(taskId, SyncState.IDLE, now)
                SyncLog.info(applicationContext, title, getString(R.string.realtime_status_synced))
            } else if (!isNetworkAvailable()) {
                task.pendingLocalChanges = true
                withDb { it.updateTask(task) }
                updateStatus(taskId, SyncState.OFFLINE, task.lastSyncTimestamp)
            } else {
                updateStatus(taskId, SyncState.ERROR, task.lastSyncTimestamp, errorText.take(120))
                SyncLog.error(applicationContext, title, errorText.ifBlank { "exitCode=$exitCode" })
            }

            val count = withDb { db -> db.allTasks.count { it.realtimeEnabled } }
            if (count > 0) {
                updateNotification(getString(R.string.realtime_notification_watching, count))
            }
        }
    }

    private fun isNetworkAvailable(): Boolean {
        val conn = WifiConnectivitiyUtil.dataConnection(applicationContext)
        return conn != WifiConnectivitiyUtil.Connection.DISCONNECTED &&
                conn != WifiConnectivitiyUtil.Connection.NOT_AVAILABLE
    }

    private fun registerNetworkCallback() {
        val cm = getSystemService(Context.CONNECTIVITY_SERVICE) as? ConnectivityManager ?: return
        connectivityManager = cm
        val request = NetworkRequest.Builder()
            .addCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET)
            .build()
        val callback = object : ConnectivityManager.NetworkCallback() {
            override fun onAvailable(network: Network) {
                serviceScope.launch {
                    delay(1000L)
                    val tasks = withDb { db -> db.allTasks.filter { it.realtimeEnabled } }
                    for (task in tasks) {
                        val st = taskStatuses[task.id]?.state
                        if (task.pendingLocalChanges || st == SyncState.OFFLINE) {
                            runSync(task.id, isPull = false)
                        } else {
                            runSync(task.id, isPull = true)
                        }
                    }
                }
            }

            override fun onLost(network: Network) {
                if (!isNetworkAvailable()) {
                    for (taskId in watchers.keys) {
                        val status = taskStatuses[taskId]
                        if (status?.state == SyncState.PENDING || status?.state == SyncState.SYNCING) {
                            markPendingOffline(taskId)
                        }
                    }
                }
            }
        }
        networkCallback = callback
        try {
            cm.registerNetworkCallback(request, callback)
        } catch (e: Exception) {
            FLog.e(TAG, "Failed to register network callback: ${e.message}")
        }
    }

    private fun unregisterNetworkCallback() {
        val callback = networkCallback ?: return
        try {
            connectivityManager?.unregisterNetworkCallback(callback)
        } catch (_: Exception) {
        }
        networkCallback = null
    }

    private fun startAsForeground(contentText: String) {
        val notification = buildNotification(contentText)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            startForeground(NOTIFICATION_ID, notification, ServiceInfo.FOREGROUND_SERVICE_TYPE_DATA_SYNC)
        } else {
            startForeground(NOTIFICATION_ID, notification)
        }
    }

    private fun updateNotification(contentText: String) {
        val nm = getSystemService(Context.NOTIFICATION_SERVICE) as? NotificationManager ?: return
        nm.notify(NOTIFICATION_ID, buildNotification(contentText))
    }

    private fun buildNotification(contentText: String): Notification {
        val openIntent = Intent(this, MainActivity::class.java)
        val pendingIntent = PendingIntent.getActivity(
            this,
            0,
            openIntent,
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )
        return NotificationCompat.Builder(this, CHANNEL_ID)
            .setContentTitle(getString(R.string.realtime_notification_title))
            .setContentText(contentText)
            .setSmallIcon(R.drawable.ic_twotone_rounded_cloud_sync_24)
            .setContentIntent(pendingIntent)
            .setOngoing(true)
            .setSilent(true)
            .setPriority(NotificationCompat.PRIORITY_LOW)
            .build()
    }

    private fun createNotificationChannel() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            val channel = NotificationChannel(
                CHANNEL_ID,
                getString(R.string.realtime_notification_title),
                NotificationManager.IMPORTANCE_LOW
            ).apply {
                description = getString(R.string.realtime_notification_channel_description)
                setShowBadge(false)
            }
            val nm = getSystemService(NotificationManager::class.java)
            nm?.createNotificationChannel(channel)
        }
    }
}
