using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;

namespace TiaAssistant.AddIn
{
    internal sealed class BlockTemplate
    {
        internal string Xml, Language, Summary;
        internal static BlockTemplate Prepare(string xml, string source, string target, string language)
        {
            WriteGuard.Validate(xml,source);
            if (string.IsNullOrWhiteSpace(target) || string.Equals(source,target,StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("请指定不同于样板的新块名。");
            language = (language ?? "").Trim().ToUpperInvariant();
            if (language != "LAD" && language != "SCL" && language != "FBD" && language != "STL")
                throw new InvalidDataException("当前仅支持 LAD、SCL、FBD 或 STL。");
            var doc = XDocument.Parse(xml,LoadOptions.PreserveWhitespace);
            var block = doc.Root.Elements().Single(e=>e.Name.LocalName.StartsWith("SW.Blocks.",StringComparison.Ordinal));
            if (block.Name.LocalName!="SW.Blocks.FC" && block.Name.LocalName!="SW.Blocks.FB")
                throw new InvalidDataException("只支持 FC 或 FB 样板，不能用数据块或组织块新建。");
            var attrs=block.Elements().Single(e=>e.Name.LocalName=="AttributeList");
            var members=attrs.Elements().Where(e=>e.Name.LocalName=="Interface")
                .Descendants().Where(e=>e.Name.LocalName=="Member").ToList();
            var networks=block.Descendants().Where(e=>e.Name.LocalName=="SW.Blocks.CompileUnit").ToList();
            foreach(var unit in networks)
            {
                if(unit.Parent?.Name.LocalName!="ObjectList" || unit.Parent.Parent!=block)
                    throw new InvalidDataException("样板网络层级异常。");
                unit.Remove();
            }
            if(block.Descendants().Any(e=>e.Name.LocalName=="NetworkSource" || e.Name.LocalName=="FlgNet" ||
                e.Name.LocalName=="StructuredText" || e.Name.LocalName.StartsWith("SW.Blocks.",StringComparison.Ordinal)))
                throw new InvalidDataException("样板仍含未识别的程序结构，已取消新建。");
            Set(attrs,"Name",target);
            Set(attrs,"Number","0");
            Set(attrs,"AutoNumber","true");
            Set(attrs,"ProgrammingLanguage",language);
            var output=doc.ToString(SaveOptions.DisableFormatting);
            WriteGuard.Validate(output,target);
            return new BlockTemplate { Xml=output, Language=language,
                Summary="新块类型  "+block.Name.LocalName.Substring(10)+" · "+language+" · 自动编号"+
                    Environment.NewLine+"移除 "+networks.Count+" 个编译单元，保留 "+members.Count+" 个接口成员（含嵌套）及样板其他属性。"};
        }

        private static void Set(XElement parent,string name,string value)
        {
            var nodes=parent.Elements().Where(e=>e.Name.LocalName==name).ToList();
            if(nodes.Count>1) throw new InvalidDataException("样板属性重复：" + name);
            if(nodes.Count==0) parent.Add(new XElement(parent.Name.Namespace+name,value));
            else nodes[0].Value=value;
        }
    }
}
