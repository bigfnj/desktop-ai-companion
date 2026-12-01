// Evaluated only in the observer's private parser engine. Program text is passed to the parser as data.
var sourceParser = Java.type("jdk.nashorn.api.scripting.ScriptUtils");

function syntax(source) {
    return JSON.parse(sourceParser.parse(source, "source-expression", true));
}

function structuralTree(ast) {
    return JSON.stringify(ast, function(name, value) { return name === "loc" ? undefined : value; });
}

function visit(node, collect) {
    if (!node || typeof node !== "object") return;
    if (node.type) collect(node);
    Object.keys(node).forEach(function(key) {
        if (key !== "loc") visit(node[key], collect);
    });
}

function mathMember(node) {
    return node && node.type === "MemberExpression" && node.object.type === "Identifier" && node.object.name === "Math";
}

function randomMember(node) {
    return mathMember(node) && !node.computed && node.property === "random";
}

function inspectCalls(ast, source) {
    var lineOffsets = [0], breaks = /\r\n|[\n\r\u2028\u2029]/g, found;
    while ((found = breaks.exec(source))) lineOffsets.push(breaks.lastIndex);
    function offset(loc) { return lineOffsets[loc.line - 1] + loc.column; }
    var aliases = Object.create(null), calls = [], observesSource = false;
    visit(ast, function(node) {
        if (node.type === "VariableDeclarator" || node.type === "AssignmentExpression") {
            var name = node.id || node.left;
            if (name && name.type === "Identifier" && randomMember(node.init || node.right)) aliases[name.name] = true;
        }
        if (node.type === "Identifier" && /^(?:__LINE__|__FILE__|__DIR__|eval|Function)$/.test(node.name)) observesSource = true;
        if (node.type === "MemberExpression") {
            var property = node.computed && node.property.type === "Literal" ? node.property.value : node.property;
            if (typeof property === "string" && /^(?:stack|fileName|lineNumber|toString|toSource|__FILE__|__LINE__|__DIR__)$/.test(property))
                observesSource = true;
        }
        if (node.type === "CallExpression") calls.push(node);
    });
    var ordinal = 0;
    var rows = calls.map(function(node) {
        var callee = node.callee, kind = "unmapped-caller";
        if (randomMember(callee) && node.arguments.length === 0) kind = "direct";
        else if (callee.type === "Identifier" && aliases[callee.name]) kind = "alias";
        else if (mathMember(callee) && callee.computed) kind = "dynamic";
        return {start: offset(node.loc.start), end: Math.min(source.length, offset(node.loc.end)),
                line: node.loc.start.line, kind: kind, ordinal: 0};
    });
    rows.sort(function(a,b) { return a.start - b.start || b.end - a.end; });
    rows.forEach(function(row) { if (row.kind === "direct") row.ordinal = ++ordinal; });
    return {rows:rows, observesSource:observesSource};
}

function inspectProgram(source) {
    var original = syntax(source), canonical = structuralTree(original), plan = inspectCalls(original, source);
    var rows = plan.rows, byLine = {}, output = source;
    rows.forEach(function(row) { byLine[row.line] = (byLine[row.line] || 0) + 1; });
    // An original line identifying just one call can be observed without rewriting a single token.
    // For colliding spans, preserve the parsed statement structure including automatic semicolon insertion.
    // The filename is observable too. The caller must compile these programs with their original identity.
    if (plan.observesSource) return {source:source, observesSource:true};
    var boundary = source.length + 1;
    for (var i = rows.length - 1; i >= 0; i--) {
        var row = rows[i];
        if (row.kind === "unmapped-caller" || byLine[row.line] === 1 || row.end > boundary) continue;
        var call = output.slice(row.start, row.end);
        var choices = ["(\n" + call + "\n)", "\n" + call + "\n"];
        for (var j = 0; j < choices.length; j++) {
            var variant = output.slice(0,row.start) + choices[j] + output.slice(row.end);
            try {
                if (structuralTree(syntax(variant)) !== canonical) continue;
            } catch (invalidLayout) { continue; }
            output = variant;
            boundary = row.start;
            break;
        }
    }
    var actual = output === source ? rows : inspectCalls(syntax(output),output).rows;
    var lines = Object.create(null);
    actual.forEach(function(row) {
        // A second possible caller at the same line makes the frame ambiguous, including an unrelated call.
        lines[row.line] = lines[row.line] !== undefined ? "unmapped-caller" :
                          row.kind === "direct" ? String(row.ordinal) : row.kind;
    });
    return {source:output, lines:lines, observesSource:false};
}
