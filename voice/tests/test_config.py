import unittest

from vrcxd_voice.config import ConfigError, Endpoint, LocalWhisper, is_local_host, load

TOKEN = "t" * 32


def env(**extra: str) -> dict[str, str]:
    return {"VOICE_TOKEN": TOKEN, **extra}


class ConfigTests(unittest.TestCase):
    def test_the_defaults_are_local_on_the_cpu_and_without_a_language_model(self):
        config = load(env())
        self.assertEqual(config.speech, LocalWhisper("/models/whisper", "cpu", "int8", 0))
        self.assertIsNone(config.llm)
        self.assertEqual(config.languages, ("en", "no"))
        self.assertEqual(config.host, "127.0.0.1")

    def test_cuda_uses_int8_float16_unless_told_otherwise(self):
        self.assertEqual(load(env(VOICE_DEVICE="cuda")).speech.compute_type, "int8_float16")
        self.assertEqual(load(env(VOICE_DEVICE="cuda", VOICE_COMPUTE_TYPE="float16")).speech.compute_type, "float16")

    def test_a_missing_short_or_odd_token_is_refused(self):
        for token in ("", "short", "t" * 31, "t" * 32 + " x", "ø" * 32):
            with self.subTest(token=token), self.assertRaises(ConfigError):
                load({"VOICE_TOKEN": token})

    def test_languages(self):
        self.assertEqual(load(env(VOICE_LANGUAGES="nb-NO, en,no")).languages, ("no", "en"))
        for languages in ("auto", "en,xx", "en,,no"):
            with self.subTest(languages=languages), self.assertRaises(ConfigError):
                load(env(VOICE_LANGUAGES=languages))

    def test_numbers_have_bounds(self):
        for name, value in (("VOICE_CONCURRENCY", "0"), ("VOICE_QUEUE", "-1"), ("VOICE_PORT", "x")):
            with self.subTest(name=name), self.assertRaises(ConfigError):
                load(env(**{name: value}))

    def test_local_services_need_no_consent(self):
        config = load(env(VOICE_LLM_URL="http://llm:8080/v1/", VOICE_LLM_MODEL="m"))
        self.assertEqual(config.llm, Endpoint("http://llm:8080/v1", "m"))

    def test_hosted_services_need_the_consent_for_what_they_get(self):
        for prefix, other in (("VOICE_STT", "VOICE_LLM"), ("VOICE_LLM", "VOICE_STT")):
            settings = env(**{f"{prefix}_URL": "https://ai.example.com/v1", f"{prefix}_MODEL": "m"})
            for consent in ({}, {f"{prefix}_HOSTED_CONSENT": "false"}, {f"{other}_HOSTED_CONSENT": "true"}):
                with self.subTest(prefix=prefix, consent=consent), self.assertRaisesRegex(ConfigError, "CONSENT"):
                    load(settings | consent)
            load(settings | {f"{prefix}_HOSTED_CONSENT": "true"})

    def test_hosted_services_need_https(self):
        with self.assertRaisesRegex(ConfigError, "https"):
            load(env(VOICE_STT_URL="http://ai.example.com/v1", VOICE_STT_MODEL="m", VOICE_STT_HOSTED_CONSENT="true"))

    def test_urls_with_credentials_or_without_a_model_are_refused(self):
        for url in ("http://u:p@llm/v1", "http://llm/v1?key=x", "ftp://llm", "llm:8080", "http://llm:x/v1"):
            with self.subTest(url=url), self.assertRaises(ConfigError):
                load(env(VOICE_LLM_URL=url, VOICE_LLM_MODEL="m"))
        with self.assertRaisesRegex(ConfigError, "VOICE_LLM_MODEL"):
            load(env(VOICE_LLM_URL="http://llm/v1"))

    def test_what_counts_as_local(self):
        for host in ("localhost", "llm", "127.0.0.1", "::1", "192.168.1.5", "10.0.0.2"):
            self.assertTrue(is_local_host(host), host)
        for host in ("ai.example.com", "nas.local", "8.8.8.8", "2606:4700::1"):
            self.assertFalse(is_local_host(host), host)

    def test_secrets_are_not_in_the_repr(self):
        config = load(env(VOICE_LLM_URL="http://llm/v1", VOICE_LLM_MODEL="m", VOICE_LLM_API_KEY="hush"))
        self.assertEqual(config.llm.api_key, "hush")
        self.assertNotIn("hush", repr(config))
        self.assertNotIn(TOKEN, repr(config))
