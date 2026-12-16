import { defineConfig } from "vite";
import react from "@vitejs/plugin-react";
import path from "node:path";

export default defineConfig({
  plugins: [react()],
  build: {
    outDir: path.resolve(__dirname, "../AuraCloud.Server/wwwroot"),
    emptyOutDir: true
  },
  server: {
    port: 5173,
    proxy: {
      "/api": "http://127.0.0.1:18090",
      "/web": "http://127.0.0.1:18090",
      "/healthz": "http://127.0.0.1:18090"
    }
  }
});
