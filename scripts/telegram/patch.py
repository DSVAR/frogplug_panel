from pathlib import Path
src=Path('mtproto/mtproto-proxy.c')
text=src.read_text()
needle="  case 'S':\n  case 'P':"
assert text.count(needle)==1
text=text.replace(needle,r"""  case 'S':
    if (!strcmp(optarg, "@accounts")) {
      FILE *keys = fopen("/etc/fp-telegram/web/backend.keys", "r");
      if (!keys) exit(1);
      char line[36], *saved = optarg;
      while (fgets(line, sizeof(line), keys)) {
        if (secret_count >= 128 || strspn(line,"0123456789abcdef") != 32 || line[32]!='\n') exit(1);
        line[32]=0;
        optarg=line;
        f_parse_option('S');
      }
      if (!secret_count || ferror(keys)) exit(1);
      fclose(keys);
      optarg=saved;
      break;
    }
    /* fall through */
  case 'P':""")
src.write_text(text)
src=Path('net/net-tcp-rpc-ext-server.c')
text=src.read_text()
assert 'ext_secret[16][16]' in text and 'ext_secret_cnt < 16' in text
src.write_text(text.replace('ext_secret[16][16]','ext_secret[128][16]').replace('ext_secret_cnt < 16','ext_secret_cnt < 128'))
