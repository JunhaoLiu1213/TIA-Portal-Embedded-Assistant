using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Xml.Linq;

namespace TiaAssistant.AddIn
{
    /// <summary>
    /// 把"网络描述"（IR，定义在 BridgeProtocol.cs）翻译成 TIA 能导入的 SimaticML 网络。
    /// 所有结构都取自本机真实工程里验证过的骨架：
    ///   触点/线圈：Powerrail -> Contact.in / Coil.in，操作数走 operand
    ///   并联    ：Powerrail 一条 Wire 挂多个入口，各分支 out 汇到 O 元件的 in1..inN（不要写 Openbranch）
    ///   比较    ：Part Name=Ge/Le/Eq/Ne/Gt/Lt + SrcType，入口脚 pre，比较值走 in1/in2
    ///   定时器  ：TON/TOF + Instance + 常量 PT，进入脚 IN，输出脚 Q，未用的 ET 用 OpenCon 占位
    ///   调用块  ：Call + CallInfo，入口脚 en
    ///   数学    ：Add/Sub/Mul/Div/Mod + SrcType，入口脚 en、能流出口 eno，结果 out 直接接目标操作数
    ///   传送    ：Move + Card=1，入口脚 en、能流出口 eno，源 in，目标 out1
    ///   转换    ：Convert + SrcType/DestType，入口脚 en、能流出口 eno，源 in，目标 out
    ///   边沿    ：PContact/NContact，入口脚 pre，操作数 operand，边沿存储位 bit，出口 out
    /// </summary>
    internal static class NetworkBuilder
    {
        private const string FlgNetNs = "http://www.siemens.com/automation/Openness/SW/NetworkSource/FlgNet/v5";

        private sealed class Ctx
        {
            public XElement Parts { get; set; }

            public XElement Wires { get; set; }

            public int Next { get; set; } = 1;

            public int Take()
            {
                return Next++;
            }
        }

        private sealed class Emitted
        {
            public string Uid { get; set; }

            public string InputPin { get; set; }

            public List<string> Outputs { get; set; } = new List<string>();
        }

        public static EditSpec ParseSpec(string json)
        {
            var serializer = new DataContractJsonSerializer(typeof(EditSpec));
            using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(json)))
            {
                return serializer.ReadObject(stream) as EditSpec;
            }
        }

        public static XElement Build(NetworkSpec spec, ref int idCounter)
        {
            var ctx = new Ctx { Parts = new XElement("Parts"), Wires = new XElement("Wires") };
            EmitChain(spec.Series ?? new List<SeriesItem>(), null, ctx);

            var flgNet = new XElement(XName.Get("FlgNet", FlgNetNs), ctx.Parts, ctx.Wires);
            return new XElement("SW.Blocks.CompileUnit",
                new XAttribute("ID", idCounter++),
                new XAttribute("CompositionName", "CompileUnits"),
                new XElement("AttributeList",
                    new XElement("NetworkSource", flgNet),
                    new XElement("ProgrammingLanguage", "LAD")),
                new XElement("ObjectList",
                    MultilingualText(ref idCounter, "Comment", spec.Comment ?? string.Empty),
                    MultilingualText(ref idCounter, "Title", string.IsNullOrWhiteSpace(spec.Title) ? "网络" : spec.Title)));
        }

        /// <summary>按顺序铺开一串元件；incoming=null 表示这是网络开头（接电源线）。</summary>
        private static List<string> EmitChain(List<SeriesItem> items, List<string> incoming, Ctx ctx)
        {
            var current = incoming;
            foreach (var item in items ?? new List<SeriesItem>())
            {
                var kind = (item.Kind ?? "contact").Trim().ToLowerInvariant();

                if (kind == "parallel")
                {
                    var entries = new List<Emitted>();
                    var rests = new List<List<SeriesItem>>();
                    foreach (var branch in item.Parallel ?? new List<SeriesItem>())
                    {
                        var branchItems = branch.Series != null && branch.Series.Count > 0
                            ? branch.Series
                            : new List<SeriesItem> { branch };
                        var head = Create(branchItems[0], ctx);
                        entries.Add(head);
                        rests.Add(branchItems.Skip(1).ToList());
                    }

                    if (entries.Count == 0)
                    {
                        continue;
                    }
                    if (entries.Count < 2)
                    {
                        throw new InvalidOperationException("parallel 至少需要 2 个分支；只有 1 个条件时请直接写该普通元件，不要套 parallel。");
                    }

                    ConnectInputs(entries, current, ctx);

                    var branchOuts = new List<string>();
                    for (var i = 0; i < entries.Count; i++)
                    {
                        branchOuts.AddRange(EmitChain(rests[i], entries[i].Outputs, ctx));
                    }

                    var orUid = ctx.Take();
                    ctx.Parts.Add(new XElement("Part",
                        new XAttribute("Name", "O"),
                        new XAttribute("UId", orUid),
                        new XElement("TemplateValue",
                            new XAttribute("Name", "Card"),
                            new XAttribute("Type", "Cardinality"),
                            branchOuts.Count.ToString())));

                    var slot = 1;
                    foreach (var outPin in branchOuts)
                    {
                        var pieces = outPin.Split('|');
                        ctx.Wires.Add(Wire(ctx.Take(),
                            new XElement("NameCon", new XAttribute("UId", pieces[0]), new XAttribute("Name", pieces[1])),
                            new XElement("NameCon", new XAttribute("UId", orUid), new XAttribute("Name", "in" + slot))));
                        slot++;
                    }

                    current = new List<string> { orUid + "|out" };
                    continue;
                }

                var emitted = Create(item, ctx);
                ConnectInputs(new List<Emitted> { emitted }, current, ctx);
                current = emitted.Outputs;
            }

            return current;
        }

        private static void ConnectInputs(List<Emitted> targets, List<string> incoming, Ctx ctx)
        {
            // 全部是"自成一段"的元件（比如计数器）时，不需要接输入
            if (targets.Count == 0 || targets.TrueForAll(t => t.InputPin == null))
            {
                return;
            }

            var wire = new XElement("Wire", new XAttribute("UId", ctx.Take()));
            if (incoming == null || incoming.Count == 0)
            {
                wire.Add(new XElement("Powerrail"));
            }
            else
            {
                foreach (var source in incoming)
                {
                    var pieces = source.Split('|');
                    wire.Add(new XElement("NameCon",
                        new XAttribute("UId", pieces[0]),
                        new XAttribute("Name", pieces[1])));
                }
            }

            foreach (var target in targets)
            {
                wire.Add(new XElement("NameCon",
                    new XAttribute("UId", target.Uid),
                    new XAttribute("Name", target.InputPin)));
            }

            ctx.Wires.Add(wire);
        }

        private static Emitted Create(SeriesItem item, Ctx ctx)
        {
            var kind = (item.Kind ?? "contact").Trim().ToLowerInvariant();
            switch (kind)
            {
                case "contact":
                    return CreateContact(item, ctx);

                case "coil":
                    return CreateCoil(item, ctx);

                case "ton":
                    return CreateTimer(item, ctx, "TON");

                case "tof":
                    return CreateTimer(item, ctx, "TOF");

                case "compare":
                    return CreateCompare(item, ctx);

                case "call":
                    return CreateCall(item, ctx);

                case "ctud":
                case "ctu":
                    return CreateCounter(item, ctx, kind == "ctu" ? "CTU" : "CTUD");

                case "add":
                case "sub":
                case "mul":
                case "div":
                case "mod":
                    return CreateMath(item, ctx, kind);

                case "move":
                    return CreateMove(item, ctx);

                case "convert":
                    return CreateConvert(item, ctx);

                case "pcontact":
                case "ncontact":
                    return CreateEdgeContact(item, ctx, kind == "pcontact" ? "PContact" : "NContact");

                default:
                    throw new InvalidOperationException("不支持的元件类型：" + item.Kind);
            }
        }

        private static Emitted CreateContact(SeriesItem item, Ctx ctx)
        {
            RequireSymbol(item, "contact");
            var access = MakeAccess(item.Symbol, ctx);
            var uid = ctx.Take();
            var part = new XElement("Part", new XAttribute("Name", "Contact"), new XAttribute("UId", uid));
            if (item.Negated == true)
            {
                part.Add(new XElement("Negated", new XAttribute("Name", "operand")));
            }

            ctx.Parts.Add(part);
            ctx.Wires.Add(Wire(ctx.Take(),
                new XElement("IdentCon", new XAttribute("UId", access)),
                new XElement("NameCon", new XAttribute("UId", uid), new XAttribute("Name", "operand"))));

            return new Emitted { Uid = uid.ToString(), InputPin = "in", Outputs = new List<string> { uid + "|out" } };
        }

        private static Emitted CreateCoil(SeriesItem item, Ctx ctx)
        {
            RequireSymbol(item, "coil");
            var access = MakeAccess(item.Symbol, ctx);
            var uid = ctx.Take();
            var name = string.Equals(item.Coil, "set", StringComparison.OrdinalIgnoreCase) ? "SCoil"
                : string.Equals(item.Coil, "reset", StringComparison.OrdinalIgnoreCase) ? "RCoil"
                : "Coil";

            ctx.Parts.Add(new XElement("Part", new XAttribute("Name", name), new XAttribute("UId", uid)));
            ctx.Wires.Add(Wire(ctx.Take(),
                new XElement("IdentCon", new XAttribute("UId", access)),
                new XElement("NameCon", new XAttribute("UId", uid), new XAttribute("Name", "operand"))));

            return new Emitted { Uid = uid.ToString(), InputPin = "in", Outputs = new List<string>() };
        }

        private static Emitted CreateTimer(SeriesItem item, Ctx ctx, string partName)
        {
            if (string.IsNullOrWhiteSpace(item.Instance))
            {
                throw new InvalidOperationException(partName + " 需要 instance（背景数据块名）");
            }

            var pt = string.IsNullOrWhiteSpace(item.Pt) ? "T#5S" : item.Pt;
            var constUid = ctx.Take();
            ctx.Parts.Add(new XElement("Access",
                new XAttribute("Scope", "TypedConstant"),
                new XAttribute("UId", constUid),
                new XElement("Constant", new XElement("ConstantValue", pt))));

            var uid = ctx.Take();
            var instanceUid = ctx.Take();
            ctx.Parts.Add(new XElement("Part",
                new XAttribute("Name", partName),
                new XAttribute("Version", "1.0"),
                new XAttribute("UId", uid),
                new XElement("Instance",
                    new XAttribute("Scope", "GlobalVariable"),
                    new XAttribute("UId", instanceUid),
                    new XElement("Component", new XAttribute("Name", item.Instance))),
                new XElement("TemplateValue",
                    new XAttribute("Name", "time_type"),
                    new XAttribute("Type", "Type"),
                    "Time")));

            ctx.Wires.Add(Wire(ctx.Take(),
                new XElement("IdentCon", new XAttribute("UId", constUid)),
                new XElement("NameCon", new XAttribute("UId", uid), new XAttribute("Name", "PT"))));
            ctx.Wires.Add(Wire(ctx.Take(),
                new XElement("NameCon", new XAttribute("UId", uid), new XAttribute("Name", "ET")),
                new XElement("OpenCon", new XAttribute("UId", ctx.Take()))));

            return new Emitted { Uid = uid.ToString(), InputPin = "IN", Outputs = new List<string> { uid + "|Q" } };
        }

        private static Emitted CreateCompare(SeriesItem item, Ctx ctx)
        {
            RequireSymbol(item, "compare");
            var operand = MakeAccess(item.Symbol, ctx);
            var constant = MakeConstant(item.Value ?? "0", item.Type ?? "Int", ctx);

            var op = (item.Op ?? "eq").Trim().ToLowerInvariant();
            var partName =
                op == "ge" ? "Ge" :
                op == "le" ? "Le" :
                op == "ne" ? "Ne" :
                op == "gt" ? "Gt" :
                op == "lt" ? "Lt" : "Eq";

            var uid = ctx.Take();
            ctx.Parts.Add(new XElement("Part",
                new XAttribute("Name", partName),
                new XAttribute("UId", uid),
                new XElement("TemplateValue",
                    new XAttribute("Name", "SrcType"),
                    new XAttribute("Type", "Type"),
                    item.Type ?? "Int")));

            ctx.Wires.Add(Wire(ctx.Take(),
                new XElement("IdentCon", new XAttribute("UId", operand)),
                new XElement("NameCon", new XAttribute("UId", uid), new XAttribute("Name", "in1"))));
            ctx.Wires.Add(Wire(ctx.Take(),
                new XElement("IdentCon", new XAttribute("UId", constant)),
                new XElement("NameCon", new XAttribute("UId", uid), new XAttribute("Name", "in2"))));

            return new Emitted { Uid = uid.ToString(), InputPin = "pre", Outputs = new List<string> { uid + "|out" } };
        }

        /// <summary>
        /// 数学函数 ADD/SUB/MUL/DIV/MOD：结构取自 TIA V21 导出的 Add/Sub/Mul/Div/Mod 样板。
        /// en 接能流、eno 继续能流；in1/in2 接操作数，out 是数值结果，直接接目标操作数。
        /// Add/Mul 显式写 Card=2，其余沿用样板（默认两个输入）。
        /// </summary>
        private static Emitted CreateMath(SeriesItem item, Ctx ctx, string kind)
        {
            var partName = kind == "add" ? "Add" : kind == "sub" ? "Sub" : kind == "mul" ? "Mul" : kind == "div" ? "Div" : "Mod";
            RequireAccess(item.Out, partName + " 的 out（结果目标）");

            var type = DataType(item);
            var uid = ctx.Take();
            var part = new XElement("Part",
                new XAttribute("Name", partName),
                new XAttribute("UId", uid),
                new XElement("TemplateValue",
                    new XAttribute("Name", "SrcType"),
                    new XAttribute("Type", "Type"),
                    type));
            if (kind == "add" || kind == "mul")
            {
                part.Add(new XElement("TemplateValue",
                    new XAttribute("Name", "Card"),
                    new XAttribute("Type", "Cardinality"),
                    "2"));
            }

            ctx.Parts.Add(part);
            var first = MakeOperand(item.In1, type, ctx, partName + " 的 in1");
            var second = MakeOperand(item.In2, type, ctx, partName + " 的 in2");
            var result = MakeAccess(item.Out, ctx);
            ctx.Wires.Add(Wire(ctx.Take(),
                new XElement("IdentCon", new XAttribute("UId", first)),
                new XElement("NameCon", new XAttribute("UId", uid), new XAttribute("Name", "in1"))));
            ctx.Wires.Add(Wire(ctx.Take(),
                new XElement("IdentCon", new XAttribute("UId", second)),
                new XElement("NameCon", new XAttribute("UId", uid), new XAttribute("Name", "in2"))));
            ctx.Wires.Add(Wire(ctx.Take(),
                new XElement("NameCon", new XAttribute("UId", uid), new XAttribute("Name", "out")),
                new XElement("IdentCon", new XAttribute("UId", result))));

            return new Emitted { Uid = uid.ToString(), InputPin = "en", Outputs = new List<string> { uid + "|eno" } };
        }

        /// <summary>
        /// MOVE 传送：结构取自 TIA V21 导出的 Move 样板。Card=1，en/eno 接能流，
        /// 源接 in（纯数字常量按 type 写成 LiteralConstant），目标接 out1。
        /// </summary>
        private static Emitted CreateMove(SeriesItem item, Ctx ctx)
        {
            RequireAccess(item.Out, "move 的 out（目标）");

            var type = DataType(item);
            var uid = ctx.Take();
            ctx.Parts.Add(new XElement("Part",
                new XAttribute("Name", "Move"),
                new XAttribute("UId", uid),
                new XElement("TemplateValue",
                    new XAttribute("Name", "Card"),
                    new XAttribute("Type", "Cardinality"),
                    "1")));
            var source = MakeOperand(item.In1, type, ctx, "move 的 in1（源）");
            var target = MakeAccess(item.Out, ctx);
            ctx.Wires.Add(Wire(ctx.Take(),
                new XElement("IdentCon", new XAttribute("UId", source)),
                new XElement("NameCon", new XAttribute("UId", uid), new XAttribute("Name", "in"))));
            ctx.Wires.Add(Wire(ctx.Take(),
                new XElement("NameCon", new XAttribute("UId", uid), new XAttribute("Name", "out1")),
                new XElement("IdentCon", new XAttribute("UId", target))));

            return new Emitted { Uid = uid.ToString(), InputPin = "en", Outputs = new List<string> { uid + "|eno" } };
        }

        /// <summary>
        /// CONVERT 数据类型转换：SrcType 是源类型（item.Type），DestType 是目标类型（item.DestType）。
        /// 入口脚 en、能流出口 eno，源 in，目标 out。
        /// </summary>
        private static Emitted CreateConvert(SeriesItem item, Ctx ctx)
        {
            RequireAccess(item.Out, "convert 的 out（目标）");
            if (string.IsNullOrWhiteSpace(item.DestType))
            {
                throw new InvalidOperationException("convert 需要 destType（目标类型，例如 Real / DInt）");
            }

            var type = DataType(item);
            var destType = item.DestType.Trim();
            var uid = ctx.Take();
            ctx.Parts.Add(new XElement("Part",
                new XAttribute("Name", "Convert"),
                new XAttribute("UId", uid),
                new XElement("TemplateValue",
                    new XAttribute("Name", "SrcType"),
                    new XAttribute("Type", "Type"),
                    type),
                new XElement("TemplateValue",
                    new XAttribute("Name", "DestType"),
                    new XAttribute("Type", "Type"),
                    destType)));
            var source = MakeOperand(item.In1, type, ctx, "convert 的 in1（源）");
            var target = MakeAccess(item.Out, ctx);
            ctx.Wires.Add(Wire(ctx.Take(),
                new XElement("IdentCon", new XAttribute("UId", source)),
                new XElement("NameCon", new XAttribute("UId", uid), new XAttribute("Name", "in"))));
            ctx.Wires.Add(Wire(ctx.Take(),
                new XElement("NameCon", new XAttribute("UId", uid), new XAttribute("Name", "out")),
                new XElement("IdentCon", new XAttribute("UId", target))));

            return new Emitted { Uid = uid.ToString(), InputPin = "en", Outputs = new List<string> { uid + "|eno" } };
        }

        /// <summary>
        /// 上升沿 PContact / 下降沿 NContact：取自本机真实工程导出的引脚。
        /// 入口脚 pre，操作数 operand，边沿存储位 bit，出口 out（继续能流）。
        /// </summary>
        private static Emitted CreateEdgeContact(SeriesItem item, Ctx ctx, string partName)
        {
            RequireAccess(item.Symbol, partName + " 的 symbol（操作数）");
            RequireAccess(item.Bit, partName + " 的 bit（边沿存储位，Bool 变量）");
            if (item.Symbol.Count == item.Bit.Count
                && item.Symbol.Zip(item.Bit, (a, b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase)).All(same => same))
            {
                throw new InvalidOperationException(partName + " 的 bit 不能与操作数 symbol 是同一个变量。");
            }

            var operand = MakeAccess(item.Symbol, ctx);
            var bit = MakeAccess(item.Bit, ctx);
            var uid = ctx.Take();
            ctx.Parts.Add(new XElement("Part", new XAttribute("Name", partName), new XAttribute("UId", uid)));
            ctx.Wires.Add(Wire(ctx.Take(),
                new XElement("IdentCon", new XAttribute("UId", operand)),
                new XElement("NameCon", new XAttribute("UId", uid), new XAttribute("Name", "operand"))));
            ctx.Wires.Add(Wire(ctx.Take(),
                new XElement("IdentCon", new XAttribute("UId", bit)),
                new XElement("NameCon", new XAttribute("UId", uid), new XAttribute("Name", "bit"))));

            return new Emitted { Uid = uid.ToString(), InputPin = "pre", Outputs = new List<string> { uid + "|out" } };
        }

        private static string DataType(SeriesItem item)
        {
            return string.IsNullOrWhiteSpace(item.Type) ? "Int" : item.Type.Trim();
        }

        /// <summary>校验新指令的操作数路径：逐级变量名，不允许把下标/点号塞进一个名字。</summary>
        private static void RequireAccess(List<string> path, string what)
        {
            if (path == null || path.Count == 0)
            {
                throw new InvalidOperationException(what + " 缺少操作数（逐级变量名数组，或纯数字常量）。");
            }

            if (path.Any(x => string.IsNullOrWhiteSpace(x) || x != x.Trim()))
            {
                throw new InvalidOperationException(what + " 的变量名不能为空或带首尾空白。");
            }

            if (path.Any(x => x.IndexOfAny(new[] { '.', '[', ']', '\r', '\n' }) >= 0))
            {
                throw new InvalidOperationException(what + " 需要逐级变量名，不能在单个名字里写下标或点号。");
            }
        }

        /// <summary>新指令的输入操作数：一项纯数字 → 字面常量；其余 → 变量访问。</summary>
        private static string MakeOperand(List<string> operand, string type, Ctx ctx, string what)
        {
            if (operand != null && operand.Count == 1 && IsNumericLiteral(operand[0]))
            {
                return MakeConstant(operand[0].Trim(), type, ctx);
            }

            RequireAccess(operand, what);
            return MakeAccess(operand, ctx);
        }

        private static bool IsNumericLiteral(string text)
        {
            decimal value;
            return !string.IsNullOrWhiteSpace(text)
                && decimal.TryParse(text.Trim(),
                    NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent,
                    CultureInfo.InvariantCulture, out value);
        }

        /// <summary>
        /// 计数器：CTUD 引脚 CU/CD/R/LD/PV/CV/QD（取自工程里真实的 楼层计数 网络）。
        /// 每个条件用一个触点从电源线接进对应引脚；未接的条件和 QD 用 OpenCon 占位。
        /// </summary>
        private static Emitted CreateCounter(SeriesItem item, Ctx ctx, string partName)
        {
            if (string.IsNullOrWhiteSpace(item.Instance))
            {
                throw new InvalidOperationException(partName + " 需要 instance（背景数据块名）");
            }

            var type = string.IsNullOrWhiteSpace(item.Type) ? "Int" : item.Type;
            var constUid = MakeConstant(item.Value ?? "0", type, ctx);

            var uid = ctx.Take();
            var instanceUid = ctx.Take();
            ctx.Parts.Add(new XElement("Part",
                new XAttribute("Name", partName),
                new XAttribute("Version", "1.0"),
                new XAttribute("UId", uid),
                new XElement("Instance",
                    new XAttribute("Scope", "GlobalVariable"),
                    new XAttribute("UId", instanceUid),
                    new XElement("Component", new XAttribute("Name", item.Instance))),
                new XElement("TemplateValue",
                    new XAttribute("Name", "value_type"),
                    new XAttribute("Type", "Type"),
                    type)));

            ctx.Wires.Add(Wire(ctx.Take(),
                new XElement("IdentCon", new XAttribute("UId", constUid)),
                new XElement("NameCon", new XAttribute("UId", uid), new XAttribute("Name", "PV"))));

            var conditions = new List<KeyValuePair<string, List<string>>>
            {
                new KeyValuePair<string, List<string>>("CU", item.Cu)
            };
            if (partName == "CTUD")
            {
                conditions.Add(new KeyValuePair<string, List<string>>("CD", item.Cd));
            }

            conditions.Add(new KeyValuePair<string, List<string>>("R", item.R));
            if (partName == "CTUD")
            {
                conditions.Add(new KeyValuePair<string, List<string>>("LD", item.Ld));
            }

            var terminals = new List<string>();
            foreach (var condition in conditions)
            {
                if (condition.Value == null || condition.Value.Count == 0)
                {
                    ctx.Wires.Add(Wire(ctx.Take(),
                        new XElement("NameCon", new XAttribute("UId", uid), new XAttribute("Name", condition.Key)),
                        new XElement("OpenCon", new XAttribute("UId", ctx.Take()))));
                    continue;
                }

                var access = MakeAccess(condition.Value, ctx);
                var contactUid = ctx.Take();
                ctx.Parts.Add(new XElement("Part", new XAttribute("Name", "Contact"), new XAttribute("UId", contactUid)));
                ctx.Wires.Add(Wire(ctx.Take(),
                    new XElement("IdentCon", new XAttribute("UId", access)),
                    new XElement("NameCon", new XAttribute("UId", contactUid), new XAttribute("Name", "operand"))));
                ctx.Wires.Add(Wire(ctx.Take(),
                    new XElement("NameCon", new XAttribute("UId", contactUid), new XAttribute("Name", "out")),
                    new XElement("NameCon", new XAttribute("UId", uid), new XAttribute("Name", condition.Key))));
                terminals.Add(contactUid.ToString());
            }

            if (terminals.Count > 0)
            {
                var rail = new XElement("Wire", new XAttribute("UId", ctx.Take()), new XElement("Powerrail"));
                foreach (var terminal in terminals)
                {
                    rail.Add(new XElement("NameCon", new XAttribute("UId", terminal), new XAttribute("Name", "in")));
                }

                ctx.Wires.Add(rail);
            }

            if (item.Cv != null && item.Cv.Count > 0)
            {
                var outAccess = MakeAccess(item.Cv, ctx);
                ctx.Wires.Add(Wire(ctx.Take(),
                    new XElement("NameCon", new XAttribute("UId", uid), new XAttribute("Name", "CV")),
                    new XElement("IdentCon", new XAttribute("UId", outAccess))));
            }
            else
            {
                ctx.Wires.Add(Wire(ctx.Take(),
                    new XElement("NameCon", new XAttribute("UId", uid), new XAttribute("Name", "CV")),
                    new XElement("OpenCon", new XAttribute("UId", ctx.Take()))));
            }

            if (partName == "CTUD")
            {
                ctx.Wires.Add(Wire(ctx.Take(),
                    new XElement("NameCon", new XAttribute("UId", uid), new XAttribute("Name", "QD")),
                    new XElement("OpenCon", new XAttribute("UId", ctx.Take()))));
            }

            // 自成一整段，不参与前后串联
            return new Emitted { Uid = uid.ToString(), InputPin = null, Outputs = new List<string>() };
        }

        private static Emitted CreateCall(SeriesItem item, Ctx ctx)        {
            if (string.IsNullOrWhiteSpace(item.Block))
            {
                throw new InvalidOperationException("call 需要 block（被调用块名）");
            }

            var uid = ctx.Take();
            ctx.Parts.Add(new XElement("Call",
                new XAttribute("UId", uid),
                new XElement("CallInfo",
                    new XAttribute("Name", item.Block),
                    new XAttribute("BlockType", string.IsNullOrWhiteSpace(item.BlockType) ? "FC" : item.BlockType))));

            return new Emitted { Uid = uid.ToString(), InputPin = "en", Outputs = new List<string>() };
        }

        private static void RequireSymbol(SeriesItem item, string what)
        {
            if (item.Symbol == null || item.Symbol.Count == 0)
            {
                throw new InvalidOperationException(what + " 缺少 symbol");
            }
        }

        private static string MakeAccess(List<string> symbol, Ctx ctx)
        {
            var uid = ctx.Take();
            var access = new XElement("Access",
                new XAttribute("Scope", "GlobalVariable"),
                new XAttribute("UId", uid));
            var symbolElement = new XElement("Symbol");
            foreach (var component in symbol)
            {
                symbolElement.Add(new XElement("Component", new XAttribute("Name", component)));
            }

            access.Add(symbolElement);
            ctx.Parts.Add(access);
            return uid.ToString();
        }

        private static string MakeConstant(string value, string type, Ctx ctx)
        {
            var uid = ctx.Take();
            ctx.Parts.Add(new XElement("Access",
                new XAttribute("Scope", "LiteralConstant"),
                new XAttribute("UId", uid),
                new XElement("Constant",
                    new XElement("ConstantType", type),
                    new XElement("ConstantValue", value))));
            return uid.ToString();
        }

        private static XElement Wire(int uid, params XElement[] connections)
        {
            var wire = new XElement("Wire", new XAttribute("UId", uid));
            foreach (var connection in connections)
            {
                wire.Add(connection);
            }

            return wire;
        }

        private static XElement MultilingualText(ref int idCounter, string composition, string text)
        {
            var itemId = idCounter++;
            var textId = idCounter++;
            return new XElement("MultilingualText",
                new XAttribute("ID", itemId),
                new XAttribute("CompositionName", composition),
                new XElement("ObjectList",
                    new XElement("MultilingualTextItem",
                        new XAttribute("ID", textId),
                        new XAttribute("CompositionName", "Items"),
                        new XElement("AttributeList",
                            new XElement("Culture", "zh-CN"),
                            new XElement("Text", text)))));
        }
    }
}
