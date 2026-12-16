package ca.pkay.rcloneexplorer.RemoteConfig

import android.content.Context
import android.os.Bundle
import android.view.LayoutInflater
import android.view.View
import android.view.ViewGroup
import androidx.fragment.app.Fragment
import androidx.recyclerview.widget.LinearLayoutManager
import androidx.recyclerview.widget.RecyclerView
import ca.pkay.rcloneexplorer.R
import ca.pkay.rcloneexplorer.Rclone
import ca.pkay.rcloneexplorer.RecyclerViewAdapters.RemoteConfigListItemAdapter
import ca.pkay.rcloneexplorer.RemoteConfig.ProviderListFragment.SelectionChangedListener
import ca.pkay.rcloneexplorer.rclone.Provider
import com.google.android.material.floatingactionbutton.FloatingActionButton


class ProviderListFragment(private var mPreselection: String? = "sftp") : Fragment() {
    constructor() : this("sftp")
    interface ProviderSelectedListener {
        fun onProviderSelected(provider: Provider)
        fun onAuraLinkImported(providerName: String, prefill: HashMap<String, String>)
    }

    fun interface SelectionChangedListener {
        fun onProviderChanged(provider: Provider)
    }

    private var mRclone: Rclone? = null

    private var mProviders: List<Provider> = listOf()
    private var mProviderFilter = ""
    private var mSelectedProvider: Provider? = null
    private var mProviderSelectedListener: ProviderSelectedListener? = null

    private var mSelectionChangeListener = SelectionChangedListener {
        mSelectedProvider = it
        mFab?.visibility = View.VISIBLE
    }

    private var mRootView: View? = null
    private var mFab: FloatingActionButton? = null


    companion object {
        private val ALLOWED_PROVIDERS = setOf("sftp", "webdav")

        @JvmStatic
        fun newProviderListConfig(): ProviderListFragment {
            return ProviderListFragment("sftp")
        }

        @JvmStatic
        fun newProviderListConfig(preselection: String?): ProviderListFragment {
            return ProviderListFragment(preselection ?: "sftp")
        }
    }


    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        mRclone = Rclone(this.context)
        mProviders = (mRclone?.providers ?: listOf()).filter { it.name in ALLOWED_PROVIDERS }
    }

    override fun onCreateView(inflater: LayoutInflater, container: ViewGroup?, savedInstanceState: Bundle?): View? {
        val view = inflater.inflate(R.layout.fragment_config_list, container, false)
        mRootView = view
        mFab = view.findViewById(R.id.next)
        setClickListeners(view)
        return view
    }

    override fun onAttach(context: Context) {
        super.onAttach(context)
        mProviderSelectedListener = if (context is ProviderSelectedListener) {
            context
        } else {
            throw RuntimeException("$context must implement ProviderSelectedListener")
        }
    }

    override fun onDetach() {
        super.onDetach()
        mProviderSelectedListener = null
    }

    private fun setClickListeners(view: View) {
        mFab?.setOnClickListener {
            if(mSelectedProvider != null) {
                mProviderSelectedListener?.onProviderSelected(mSelectedProvider!!)
            }
        }

        view.findViewById<View>(R.id.import_auracloud_btn)?.setOnClickListener {
            showImportDialog()
        }

        val recyclerView: RecyclerView = view.findViewById(R.id.config_content)
        recyclerView.adapter = updateList()
        recyclerView.layoutManager = LinearLayoutManager(context)
    }

    private fun showImportDialog() {
        val ctx = context ?: return
        val clipboard = ctx.getSystemService(Context.CLIPBOARD_SERVICE) as? android.content.ClipboardManager
        val clipText = clipboard?.primaryClip?.getItemAt(0)?.coerceToText(ctx)?.toString().orEmpty()
        val input = android.widget.EditText(ctx).apply {
            hint = "auracloud://connect?..."
            if (clipText.trim().startsWith("auracloud://", true) || clipText.trim().startsWith("{")) {
                setText(clipText.trim())
            }
        }
        val radioGroup = android.widget.RadioGroup(ctx).apply {
            val padTop = (12 * resources.displayMetrics.density).toInt()
            setPadding(0, padTop, 0, 0)
            listOf(
                0 to "SFTP (через интернет)",
                1 to "SFTP (локальная сеть LAN)",
                2 to "WebDAV (HTTPS)"
            ).forEach { (id, label) ->
                addView(android.widget.RadioButton(ctx).apply {
                    this.id = id
                    text = label
                })
            }
            check(0)
        }
        val container = android.widget.LinearLayout(ctx).apply {
            orientation = android.widget.LinearLayout.VERTICAL
            val pad = (16 * resources.displayMetrics.density).toInt()
            setPadding(pad, pad / 2, pad, 0)
            addView(input)
            addView(radioGroup)
        }
        androidx.appcompat.app.AlertDialog.Builder(ctx)
            .setTitle("Импорт профиля AuraCloud")
            .setMessage("Вставьте ссылку auracloud:// из веб-портала")
            .setView(container)
            .setPositiveButton("Импортировать") { _, _ ->
                val mode = when (radioGroup.checkedRadioButtonId) {
                    1 -> "lan"
                    2 -> "webdav"
                    else -> "sftp"
                }
                applyLink(input.text?.toString().orEmpty(), mode = mode)
            }
            .setNegativeButton("Отмена", null)
            .show()
    }

    private fun applyLink(raw: String, mode: String) {
        val parsed = RemoteConfig.parseAuraConnectInput(raw)
        if (parsed == null) {
            android.widget.Toast.makeText(context, "Неверный формат ссылки auracloud://", android.widget.Toast.LENGTH_SHORT).show()
            return
        }
        val (providerName, map) = when (mode) {
            "webdav" -> "webdav" to hashMapOf(
                "url" to (parsed["webdav"] ?: ""),
                "vendor" to "other",
                "user" to (parsed["user"] ?: "")
            )
            "lan" -> "sftp" to hashMapOf(
                "host" to (parsed["lan"]?.takeIf { it.isNotBlank() } ?: parsed["sftp"] ?: ""),
                "port" to (parsed["port"] ?: "2022"),
                "user" to (parsed["user"] ?: "")
            )
            else -> "sftp" to hashMapOf(
                "host" to (parsed["sftp"] ?: ""),
                "port" to (parsed["port"] ?: "2022"),
                "user" to (parsed["user"] ?: "")
            )
        }
        mProviderSelectedListener?.onAuraLinkImported(providerName, map)
    }

    fun updateList(): RemoteConfigListItemAdapter {
        var filteredProvider = mProviders
        if(mProviderFilter.isNotBlank()) {
            filteredProvider = filteredProvider.filter {
                it.name.contains(mProviderFilter, true) ||
                        it.description.contains(mProviderFilter, true)
            }
        }

        return RemoteConfigListItemAdapter(
            ArrayList(filteredProvider.sortedWith(compareBy { it.name })),
            requireContext(),
            mSelectionChangeListener,
            mPreselection
        )

    }

    fun setSearchterm (term: String) {
        mProviderFilter = term

        if(mRootView != null) {
            val recyclerView: RecyclerView = (mRootView as View).findViewById(R.id.config_content)
            recyclerView.adapter = updateList()
            recyclerView.layoutManager = LinearLayoutManager(context)
        }
    }
}