# tflint: regras além do "terraform validate" (nomes, variáveis sem tipo/descrição, versões sem trava...)
config {
  call_module_type = "local"
}

plugin "terraform" {
  enabled = true
  preset  = "recommended"
}
