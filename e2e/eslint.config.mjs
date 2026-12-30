import js from "@eslint/js";
import tseslint from "@typescript-eslint/eslint-plugin";
import prettier from "eslint-config-prettier";
import { defineConfig, globalIgnores } from "eslint/config";

export default defineConfig([
  globalIgnores(["test-results/", "playwright-report/"]),
  {
    files: ["**/*.ts"],
    extends: [js.configs.recommended, tseslint.configs["flat/recommended"], prettier],
  },
]);
