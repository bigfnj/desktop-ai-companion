package org.desktopcompanion.parity;

import java.io.IOException;
import java.io.InputStream;
import java.io.InputStreamReader;
import java.util.HashMap;
import java.util.IdentityHashMap;
import java.util.Map;
import javax.script.Compilable;
import javax.script.CompiledScript;
import javax.script.Invocable;
import javax.script.ScriptContext;
import javax.script.ScriptEngine;
import javax.script.ScriptException;
import jdk.nashorn.api.scripting.ClassFilter;
import jdk.nashorn.api.scripting.NashornException;
import jdk.nashorn.api.scripting.NashornScriptEngineFactory;
import jdk.nashorn.api.scripting.ScriptObjectMirror;
import org.w3c.dom.Attr;

/** One observer per isolated oracle JVM. The application's script engine retains its original class filter. */
public final class ScriptDrawObserver {
    private static final Map<Attr, Definition> attributes = new IdentityHashMap<Attr, Definition>();
    private static final Map<String, Definition> values = new IdentityHashMap<String, Definition>();
    private static final Map<String, Definition> programs = new HashMap<String, Definition>();
    private static final ThreadLocal<Definition> compiling = new ThreadLocal<Definition>();
    private static Invocable parser;

    private ScriptDrawObserver() { }

    public static final class Site {
        public final Attr attribute;
        public final int ordinal;
        public final String reason;

        private Site(Attr attribute, int ordinal, String reason) {
            this.attribute = attribute;
            this.ordinal = ordinal;
            this.reason = reason;
        }
    }

    private static final Site UNMAPPED = new Site(null, 0, "unmapped-caller");

    private static final class Definition {
        final Attr attribute;
        final String value;
        final String filename;
        final Map<Integer, Site> sites = new HashMap<Integer, Site>();
        String prepared;
        boolean useFilename;

        Definition(Attr attribute, String source, int id) {
            this.attribute = attribute;
            // The original reader copies strings through maps and lists. Identity follows those copies by reference.
            this.value = new String(source);
            this.filename = "parity-xml-attribute-" + id + ".js";
        }

        void prepare(String body) throws ScriptException {
            if (prepared != null) return;
            try {
                ScriptObjectMirror analysis = (ScriptObjectMirror)parser.invokeFunction("inspectProgram", body);
                if (Boolean.TRUE.equals(analysis.getMember("observesSource"))) {
                    prepared = body;
                    return;
                }
                ScriptObjectMirror lines = (ScriptObjectMirror)analysis.getMember("lines");
                for (String line : lines.keySet()) {
                    String location = String.valueOf(lines.getMember(line));
                    Site site;
                    if (location.equals("alias") || location.equals("dynamic")) {
                        site = new Site(null, 0, location);
                    } else if (location.equals("unmapped-caller")) {
                        site = UNMAPPED;
                    } else {
                        site = new Site(attribute, Integer.parseInt(location), null);
                    }
                    sites.put(Integer.valueOf(line), site);
                }
                prepared = String.valueOf(analysis.getMember("source"));
                useFilename = true;
            } catch (NoSuchMethodException fault) {
                throw new IllegalStateException("V1_SCRIPT_SITE_PARSER_MISSING", fault);
            } catch (ScriptException unsupported) {
                // The actual source compiler decides whether the original program is valid.
                sites.clear();
                prepared = body;
            }
        }
    }

    public static void enable() throws ScriptException, IOException {
        if (parser != null) return;
        ScriptEngine analysis = new NashornScriptEngineFactory().getScriptEngine(new ClassFilter() {
            public boolean exposeToScripts(String name) {
                return "jdk.nashorn.api.scripting.ScriptUtils".equals(name);
            }
        });
        InputStream grammar = ScriptDrawObserver.class.getResourceAsStream("script-draw-grammar.js");
        if (grammar == null) throw new IOException("V1_SCRIPT_SITE_PARSER_MISSING");
        InputStreamReader reader = new InputStreamReader(grammar, "UTF-8");
        try {
            analysis.eval(reader);
        } finally {
            reader.close();
        }
        parser = (Invocable)analysis;
    }

    public static boolean enabled() { return parser != null; }

    public static String attribute(Attr attribute) {
        String value = attribute.getValue();
        if (!enabled() || !(value.startsWith("${") || value.startsWith("#{")) || !value.endsWith("}")) return value;
        Definition definition = attributes.get(attribute);
        if (definition == null) {
            definition = new Definition(attribute, value, attributes.size() + 1);
            attributes.put(attribute, definition);
            values.put(definition.value, definition);
            programs.put(definition.filename, definition);
        }
        return definition.value;
    }

    public static Object enter(String original) {
        if (!enabled()) return null;
        Definition previous = compiling.get();
        compiling.set(values.get(original));
        return previous;
    }

    public static void leave(Object previous) {
        if (!enabled()) return;
        if (previous == null) compiling.remove();
        else compiling.set((Definition)previous);
    }

    public static CompiledScript compile(ScriptEngine engine, String body) throws ScriptException {
        Definition definition = compiling.get();
        if (definition == null) return ((Compilable)engine).compile(body);
        synchronized (engine) {
            definition.prepare(body);
            if (!definition.useFilename) return ((Compilable)engine).compile(body);
            ScriptContext context = engine.getContext();
            Object previous = context.getAttribute(ScriptEngine.FILENAME, ScriptContext.ENGINE_SCOPE);
            context.setAttribute(ScriptEngine.FILENAME, definition.filename, ScriptContext.ENGINE_SCOPE);
            try {
                return ((Compilable)engine).compile(definition.prepared);
            } finally {
                if (previous == null) context.removeAttribute(ScriptEngine.FILENAME, ScriptContext.ENGINE_SCOPE);
                else context.setAttribute(ScriptEngine.FILENAME, previous, ScriptContext.ENGINE_SCOPE);
            }
        }
    }

    public static Site currentSite() {
        StackTraceElement[] frames = NashornException.getScriptFrames(new Throwable());
        // Frame zero is the installed Math.random function. Only its immediate caller can own this draw.
        if (frames.length < 2) return UNMAPPED;
        Definition definition = programs.get(frames[1].getFileName());
        if (definition == null) return UNMAPPED;
        Site site = definition.sites.get(Integer.valueOf(frames[1].getLineNumber()));
        return site == null ? UNMAPPED : site;
    }
}
