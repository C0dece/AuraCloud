package ca.pkay.rcloneexplorer.Services

import android.os.Build
import android.os.FileObserver
import java.io.File
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicLong

class RecursiveFileObserver(
    private val rootDir: File,
    private val onEventCallback: (event: Int, path: String) -> Unit
) {
    private val observers = mutableMapOf<String, FileObserver>()
    private val lock = Any()
    private val isPulling = AtomicBoolean(false)
    private val suppressUntilMs = AtomicLong(0L)
    private val isStarted = AtomicBoolean(false)

    companion object {
        const val WATCH_MASK = FileObserver.CREATE or
                FileObserver.CLOSE_WRITE or
                FileObserver.MOVED_FROM or
                FileObserver.MOVED_TO or
                FileObserver.DELETE or
                FileObserver.DELETE_SELF

        private val OBSIDIAN_WORKSPACE_REGEX = Regex("^\\.obsidian/workspace.*\\.json$", RegexOption.IGNORE_CASE)

        fun shouldIgnore(relativePath: String): Boolean {
            val normalized = relativePath.replace('\\', '/').trimStart('/')
            if (normalized.isEmpty()) return false

            val segments = normalized.split('/')
            val fileName = segments.last()

            if (segments.any { it.equals(".trash", ignoreCase = true) }) return true
            if (normalized.startsWith(".obsidian/cache", ignoreCase = true)) return true
            if (fileName.endsWith(".tmp", ignoreCase = true)) return true
            if (fileName.contains(".conflict", ignoreCase = true)) return true
            if (fileName.startsWith(".") && fileName.endsWith(".swp", ignoreCase = true)) return true
            if (OBSIDIAN_WORKSPACE_REGEX.matches(normalized)) return true

            return false
        }
    }

    fun startWatching() {
        if (!rootDir.exists()) {
            rootDir.mkdirs()
        }
        if (!rootDir.isDirectory) return
        if (isStarted.getAndSet(true)) return
        watchRecursive(rootDir)
    }

    fun stopWatching() {
        isStarted.set(false)
        synchronized(lock) {
            for (observer in observers.values) {
                try {
                    observer.stopWatching()
                } catch (_: Exception) {
                }
            }
            observers.clear()
        }
    }

    fun setPulling(pulling: Boolean) {
        isPulling.set(pulling)
    }

    fun finishPull(suppressMs: Long = 2000L) {
        suppressUntilMs.set(System.currentTimeMillis() + suppressMs)
        isPulling.set(false)
    }

    private fun isSuppressed(): Boolean {
        return isPulling.get() || System.currentTimeMillis() < suppressUntilMs.get()
    }

    private fun watchRecursive(dir: File) {
        if (!isStarted.get() || !dir.isDirectory) return
        val relDir = relativePathOf(dir)
        if (relDir.isNotEmpty() && shouldIgnore(relDir)) return

        registerSingle(dir)
        val children = dir.listFiles() ?: return
        for (child in children) {
            if (child.isDirectory) {
                watchRecursive(child)
            }
        }
    }

    private fun registerSingle(dir: File) {
        val dirPath = dir.absolutePath
        val observer = createObserver(dir)
        synchronized(lock) {
            if (observers.containsKey(dirPath)) return
            observers[dirPath] = observer
        }
        try {
            observer.startWatching()
        } catch (_: Exception) {
            synchronized(lock) {
                observers.remove(dirPath)
            }
        }
    }

    private fun unregisterSubtree(dirPath: String) {
        val prefix = "$dirPath/"
        val toStop = mutableListOf<FileObserver>()
        synchronized(lock) {
            val iterator = observers.entries.iterator()
            while (iterator.hasNext()) {
                val entry = iterator.next()
                if (entry.key == dirPath || entry.key.startsWith(prefix)) {
                    toStop.add(entry.value)
                    iterator.remove()
                }
            }
        }
        for (observer in toStop) {
            try {
                observer.stopWatching()
            } catch (_: Exception) {
            }
        }
    }

    private fun createObserver(dir: File): FileObserver {
        val dirPath = dir.absolutePath
        val handleEvent: (Int, String?) -> Unit = { rawEvent, name ->
            val event = rawEvent and FileObserver.ALL_EVENTS
            val targetFile = if (name.isNullOrEmpty()) dir else File(dir, name)
            val fullPath = targetFile.absolutePath

            // Maintain dynamic recursive watches even during pull suppression
            if ((event and (FileObserver.CREATE or FileObserver.MOVED_TO)) != 0 && targetFile.isDirectory) {
                watchRecursive(targetFile)
            }
            if ((event and (FileObserver.DELETE or FileObserver.DELETE_SELF or FileObserver.MOVED_FROM)) != 0) {
                if (event and FileObserver.DELETE_SELF != 0) {
                    unregisterSubtree(dirPath)
                } else if (!name.isNullOrEmpty()) {
                    unregisterSubtree(fullPath)
                }
            }

            if (!isSuppressed()) {
                val relPath = relativePathOf(targetFile)
                if (!shouldIgnore(relPath)) {
                    onEventCallback(event, fullPath)
                }
            }
        }

        return if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            object : FileObserver(dir, WATCH_MASK) {
                override fun onEvent(event: Int, path: String?) = handleEvent(event, path)
            }
        } else {
            @Suppress("DEPRECATION")
            object : FileObserver(dirPath, WATCH_MASK) {
                override fun onEvent(event: Int, path: String?) = handleEvent(event, path)
            }
        }
    }

    private fun relativePathOf(file: File): String {
        val rootPath = rootDir.absolutePath.trimEnd('/')
        val filePath = file.absolutePath
        return when {
            filePath == rootPath -> ""
            filePath.startsWith("$rootPath/") -> filePath.substring(rootPath.length + 1)
            else -> file.name
        }
    }
}
