import java.util.ArrayList;
import java.util.Arrays;
import java.util.List;
import javax.script.CompiledScript;
import javax.script.ScriptEngine;
import javax.script.ScriptEngineManager;
import javax.xml.parsers.DocumentBuilderFactory;
import org.desktopcompanion.parity.ScriptDrawObserver;
import org.w3c.dom.Attr;
import org.w3c.dom.Document;

/** Fixed programs exercise the observer in the actual patched JDK 8 oracle artifact. */
public final class ScriptDrawObserverTest {
    private static final List<String> observed = new ArrayList<String>();

    public static double draw() {
        ScriptDrawObserver.Site site = ScriptDrawObserver.currentSite();
        observed.add(site.attribute == null ? site.reason : site.attribute.getName() + "/" + site.ordinal);
        return 0.25;
    }

    private static CompiledScript compile(Document xml, ScriptEngine engine, String name, String body) throws Exception {
        Attr attribute = xml.createAttribute(name);
        attribute.setValue("${" + body + "}");
        Object previous = ScriptDrawObserver.enter(ScriptDrawObserver.attribute(attribute));
        try {
            return ScriptDrawObserver.compile(engine, body);
        } finally {
            ScriptDrawObserver.leave(previous);
        }
    }

    private static void run(CompiledScript script, String result, String... sites) throws Exception {
        observed.clear();
        Object value = script.eval();
        if (!result.equals(String.valueOf(value)) || !observed.equals(Arrays.asList(sites))) {
            throw new AssertionError("expected " + result + " " + Arrays.toString(sites) + ", observed " + value + " " + observed);
        }
        System.out.println("PASS " + result + " " + observed);
    }

    public static void main(String[] args) throws Exception {
        ScriptDrawObserver.enable();
        Document xml = DocumentBuilderFactory.newInstance().newDocumentBuilder().newDocument();
        ScriptEngine engine = new ScriptEngineManager().getEngineByName("nashorn");
        engine.put(ScriptEngine.FILENAME, "original.js");
        engine.eval("Math.random = function() { return Java.type('ScriptDrawObserverTest').draw(); };"
                  + "function outside() { return Math.random(); } var otherMath = {random: outside};");
        String same = "false ? Math.random() : Math /* direct */ . random ( )";
        CompiledScript parent = compile(xml, engine, "Parent", same);
        CompiledScript child = compile(xml, engine, "Child", same);
        run(parent, "0.25", "Parent/2");
        run(child, "0.25", "Child/2");
        run(parent, "0.25", "Parent/2");
        run(compile(xml, engine, "Indirect", "var r=Math.random; r()+Math['random']()+Math.random()"),
            "0.75", "alias", "dynamic", "Indirect/1");
        run(compile(xml, engine, "Caller", "outside()+Math.random()"), "0.5", "unmapped-caller", "Caller/1");
        run(compile(xml, engine, "Outer", "(function(Math){return Math.random();})(otherMath)"),
            "0.25", "unmapped-caller");
        run(compile(xml, engine, "Return", "(function(){return false ? Math.random() : Math.random();})()"),
            "0.25", "Return/2");
        run(compile(xml, engine, "Statements", "function f(){return 4;}\nvar x=f()\nMath.random(); x"),
            "4", "Statements/1");
        run(compile(xml, engine, "Location", "Math.random(); __FILE__"), "original.js", "unmapped-caller");
        if (!"original.js".equals(engine.get(ScriptEngine.FILENAME))) throw new AssertionError("filename scope leaked");
    }
}
