import vue from "@vitejs/plugin-vue";
import { defineConfig } from "vite";

// 控制台前端（設計 §13.2、O3-T14）：打包成靜態資源，由 fw-ops-console 的 static assets 提供。
export default defineConfig({
  root: import.meta.dirname,
  plugins: [vue()],
  build: { outDir: "dist", emptyOutDir: true },
});
