// Export a bounded sample of decompiled functions for EXE Workbench.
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
        Path output = Path.of(getScriptArgs()[0]);
        DecompInterface decompiler = new DecompInterface();
        int exported = 0;
        int attempted = 0;
        try {
            if (!decompiler.openProgram(currentProgram)) {
                throw new IllegalStateException(decompiler.getLastMessage());
            }
            try (PrintWriter writer = new PrintWriter(Files.newBufferedWriter(output, StandardCharsets.UTF_8))) {
                writer.println("/* Ghidra pseudocode for " + currentProgram.getName().replace("*/", "* /") + " */");
                FunctionIterator functions = currentProgram.getFunctionManager().getFunctions(true);
                while (functions.hasNext() && exported < 60 && attempted < 120 && !monitor.isCancelled()) {
                    Function function = functions.next();
                    if (function.isThunk() || function.isExternal()) continue;
                    attempted++;
                    DecompileResults result = decompiler.decompileFunction(function, 4, monitor);
                    if (!result.decompileCompleted() || result.getDecompiledFunction() == null) continue;
                    String code = result.getDecompiledFunction().getC();
                    if (code.length() > 100000) continue;
                    writer.println("/* Entry " + function.getEntryPoint() + " */");
                    writer.println(code);
                    exported++;
                }
                writer.println("/* Exported " + exported + " functions. */");
                if (writer.checkError()) throw new java.io.IOException("Could not write pseudocode.");
            }
        } finally {
            decompiler.dispose();
        }
        if (exported == 0) Files.deleteIfExists(output);
    }
}
