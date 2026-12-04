# 离线英汉、汉英词库

Translate 随应用提供两份 UTF-8 词表。英汉词表有 75,736 个词头、92,282 条义项，汉英词表有 121,393 个词头、197,863 条义项。义项数按词表中独立显示的一条计，同一义项中的近义词合计一条。下列许可与署名适用于词库。项目代码使用仓库自己的许可。

## 英汉词条

| 资源或标记 | 来源与改动 |
| --- | --- |
| `@src=wordnet` | Princeton WordNet 3.0 提供英文词形与词义编号，Chinese Open Wordnet 提供同一编号的中文译词。每个编号中的中文近义词合并显示，最多保留八种近义译法。匹配多个编号时按 WordNet 的英文标注语料频次和义序排序。 |
| `@src=wikdict` | 对主词库没有对应译词的词头，使用 English–Chinese FreeDict+WikDict 2026.11.26 的译词。保留上游 TEI 中的分义与词性，转换为简体，合并相同译词，略去标记残片。 |
| `@src=wordnet+edited`、`@src=wikdict+edited`、`@src=edited` | Translate 对 80 个词头选写了常用义项，例如补入功能词、解释专业含义、调整主要义项顺序。前两种标记保留所参考的底库，最后一种表示项目补入的新词条。校订稿替换该词头的自动结果，并未穷尽全部用法。 |

**Princeton WordNet 3.0** © 2006 Princeton University. All rights reserved. [项目](https://wordnet.princeton.edu/) · [原版 3.0 数据包](https://wordnetcode.princeton.edu/3.0/WNdb-3.0.tar.gz) · [完整许可与免责声明](Princeton-WordNet-LICENSE.txt)。使用了词形、词义编号、词义顺序和语料计数。

**Chinese Open Wordnet** © 2013, 2014 Francis Bond and Shan Wang. All rights reserved. [数据及许可](https://github.com/omwn/omw-data/tree/406bf83b3c507a3d1f26e88252d5d66893fd36bf/wns/cow) · [完整许可与免责声明](Chinese-Open-Wordnet-LICENSE.txt)。取固定版本的 `wn-data-cmn.tab` 中文词元，整理分词标记、繁简与重复译词。两套 WordNet 数据各自保留原许可与权利人的声明。

**FreeDict+WikDict** 的维护者与发布者为 Karl Bartel。译词由 [WikDict](https://www.wikdict.com/page/about) 从 [DBnary](https://kaiko.getalp.org/about-dbnary/) 提取的 [Wiktionary](https://www.wiktionary.org/) 贡献者词条生成，经 [FreeDict](https://freedict.org/) 发布。[固定原版 TEI 源包](https://download.freedict.org/dictionaries/eng-zho/2026.11.26/freedict-eng-zho-2026.11.26.src.tar.xz)内的词典头部指定 [CC BY-SA 4.0](https://creativecommons.org/licenses/by-sa/4.0/)。可在 [English Wiktionary](https://en.wiktionary.org/) 以词头查阅条目与编辑历史。Translate 提供的该来源词条及本项目编写的校订文案亦按 CC BY-SA 4.0 发布。

## 汉英词条

**CC-CEDICT** 由 CC-CEDICT 编辑与贡献者维护，[MDBG](https://www.mdbg.net/chinese/dictionary?page=cc-cedict) 发布，源自 CEDICT © 1997, 1998 Paul Andrew Denisowski。使用官方导出日期为 2026-10-07 的数据，[固定版本链接及 SHA-256 记录](https://github.com/oxalis-ink/cc-cedict/releases/tag/1.0%2B20261007032622)提供了原始压缩包副本。原包头及 MDBG 指定 [CC BY-SA 4.0](https://creativecommons.org/licenses/by-sa/4.0/)。本项目整理的汉英词表同样使用该许可。[CC-CEDICT 项目与贡献说明](https://cc-cedict.org/wiki/)

Translate 选取含汉字的简体词头，合并同形词，按原始分隔保留独立义项。多音词显示带声调的拼音。量词附注（`CL:`）不作为译义；释义中的繁简双写引用保留简体。一般义项排在异体字说明与姓氏等用法之前，同一读音内部沿用上游义序。仅作异体或参见说明的词仍可查到。英文义项直接取自中文词条。

## 许可与复现

CC BY-SA 4.0 的[完整法律文本](CC-BY-SA-4.0.txt)随词库分发。再分发或改编相关数据时请保留署名、许可及修改说明，并以相同许可分享改编内容。上游项目及贡献者未对 Translate 作出背书。

导入阶段使用 [OpenCC 1.1.9](https://github.com/BYVoid/OpenCC/tree/556ed22496d650bd0b13b6c163be9814637970ae/data/dictionary) 的 `TSCharacters` 和 `TSPhrases` 词表作简体转换，先匹配较长词组，再处理单字。[OpenCC 使用 Apache-2.0](https://github.com/BYVoid/OpenCC/blob/556ed22496d650bd0b13b6c163be9814637970ae/LICENSE)。这两个转换表和 OpenCC 程序均未随应用分发。

在仓库根目录运行 `python tools/import_dictionary.py --verify` 可以离线检查产物。运行 `python tools/import_dictionary.py --check` 会重新下载并校验固定输入，再比较两个词表的解压内容及许可证。去掉参数可重新生成资源。脚本保留所有下载 URL、版本及 SHA-256；校订词条单独存放于 `tools/dictionary-curation.tsv`。压缩包不会保存为下载缓存。
