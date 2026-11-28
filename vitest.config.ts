import { defineConfig } from "vitest/config";

export default defineConfig({
  test: {
    include: ["src/renderer/**/*.{test,spec}.{ts,tsx}"],
    exclude: [
      "**/node_modules/**",
      "**/target/**",
      "**/dist/**",
      "**/Новая папка/**",
    ],
  },
});
