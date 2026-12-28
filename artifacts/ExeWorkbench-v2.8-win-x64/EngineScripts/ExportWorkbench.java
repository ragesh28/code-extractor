// Export decompiled C-like pseudocode and a searchable function index JSON for EXE Workbench.
import ghidra.app.decompiler.DecompInterface;
import ghidra.app.decompiler.DecompileResults;
import ghidra.app.script.GhidraScript;
import ghidra.program.model.listing.Function;
import ghidra.program.model.listing.FunctionIterator;
import java.io.PrintWriter;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;

public class ExportWorkbench extends GhidraScript {
    @Override
    public void run() throws Exception {
        String[] args = getScriptArgs();
        Path output = Path.of(args[0]);
        int maxFunctions = args.length >= 2 ? parseIntOrDefault(args[1], 300) : 300;
        Path indexOutput = args.length >= 3 ? Path.of(args[2]) : null;
        int maxAttempted = Math.max(maxFunctions * 2, 600);

        DecompInterface decompiler = new DecompInterface();
        int exported = 0;
        int attempted = 0;
        int totalIndexed = 0;
        try {
            if (!decompiler.openProgram(currentProgram)) {
                throw new IllegalStateException(decompiler.getLastMessage());
            }
            PrintWriter indexWriter = indexOutput != null
                ? new PrintWriter(Files.newBufferedWriter(indexOutput, StandardCharsets.UTF_8))
                : null;
            try (PrintWriter writer = new PrintWriter(Files.newBufferedWriter(output, StandardCharsets.UTF_8))) {
                writer.println("/* Ghidra pseudocode for " + currentProgram.getName().replace("*/", "* /") + " */");
                if (indexWriter != null) indexWriter.println("[");

                FunctionIterator functions = currentProgram.getFunctionManager().getFunctions(true);
                while (functions.hasNext() && !monitor.isCancelled()) {
                    Function function = functions.next();
                    if (function.isThunk() || function.isExternal()) continue;

                    boolean decompiledThis = false;
                    if (exported < maxFunctions && attempted < maxAttempted) {
                        attempted++;
                        DecompileResults result = decompiler.decompileFunction(function, 10, monitor);
                        if (result.decompileCompleted() && result.getDecompiledFunction() != null) {
                            String code = result.getDecompiledFunction().getC();
                            if (code.length() <= 150000) {
                                writer.println("/* Entry " + function.getEntryPoint() + " · " + function.getName().replace("*/", "* /") + " */");
                                writer.println(code);
                                exported++;
                                decompiledThis = true;
                            }
                        }
                    }

                    if (indexWriter != null && totalIndexed < 10000) {
                        if (totalIndexed > 0) indexWriter.println(",");
                        indexWriter.print("  {\"entry\":\"" + jsonEscape(function.getEntryPoint().toString())
                            + "\",\"name\":\"" + jsonEscape(function.getName())
                            + "\",\"size\":" + function.getBody().getNumAddresses()
                            + ",\"decompiled\":" + (decompiledThis ? "true" : "false") + "}");
                        totalIndexed++;
                    }
                }
                writer.println("/* Exported " + exported + " functions (indexed " + totalIndexed + "). */");
                if (writer.checkError()) throw new java.io.IOException("Could not write pseudocode.");
                if (indexWriter != null) {
                    indexWriter.println();
                    indexWriter.println("]");
                    indexWriter.flush();
                }
            } finally {
                if (indexWriter != null) indexWriter.close();
            }
        } finally {
            decompiler.dispose();
        }
        if (exported == 0) Files.deleteIfExists(output);
    }

    private static int parseIntOrDefault(String value, int fallback) {
        try {
            int parsed = Integer.parseInt(value);
            return parsed > 0 && parsed <= 5000 ? parsed : fallback;
        } catch (NumberFormatException ignored) {
            return fallback;
        }
    }

    private static String jsonEscape(String value) {
        StringBuilder out = new StringBuilder(value.length());
        for (int i = 0; i < value.length(); i++) {
            char c = value.charAt(i);
            if (c == '\\' || c == '"') out.append('\\').append(c);
            else if (c < 0x20) out.append(' ');
            else out.append(c);
        }
        return out.toString();
    }
}
